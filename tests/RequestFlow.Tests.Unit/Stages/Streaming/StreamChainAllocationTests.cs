// .NET Framework has no GC.GetAllocatedBytesForCurrentThread, so the whole fixture is compiled out
// there and the other two targets cover it.
#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace RequestFlow.Tests.Unit.Stages;

public sealed class StreamChainAllocationTests
{
    // A pass-through stage that returns next.Invoke(...) directly is not an iterator, so it has no
    // state machine and no enumerator of its own. ChainAllocationTests already showed a singleton
    // resolution costs nothing, so there is nothing left to allocate here.
    [Fact]
    public async Task Given_A_Non_Iterator_Stream_Stage_When_Enumerating_Then_It_Allocates_No_More_Than_A_Stageless_One()
    {
        IStreamDispatcher staged = Build(o => o.AddStreamStage(typeof(PassThroughStage), s => s.AsSingleton()));
        IStreamDispatcher plain = Build();

        long stagedBytes = await MeasureAsync(staged);
        long plainBytes = await MeasureAsync(plain);

        stagedBytes.ShouldBe(plainBytes);
    }

    // The cost is per level rather than compounding, so a second async-iterator stage should not cost
    // more than the first one did.
    [Fact]
    public async Task Given_A_Second_Async_Iterator_Stream_Stage_When_Enumerating_Then_It_Costs_No_More_Than_The_First()
    {
        IStreamDispatcher plain = Build();
        IStreamDispatcher one = Build(o => o.AddStreamStage(typeof(IteratingStage), s => s.AsSingleton()));
        IStreamDispatcher two = Build(o =>
        {
            o.AddStreamStage(typeof(IteratingStage), s => s.AsSingleton());
            o.AddStreamStage(typeof(SecondIteratingStage), s => s.AsSingleton());
        });

        long firstLevel = await MeasureAsync(one) - await MeasureAsync(plain);
        long secondLevel = await MeasureAsync(two) - await MeasureAsync(one);

        firstLevel.ShouldBeGreaterThan(0);

        // A second level that costs nothing is the regression this test names, since a stage that
        // never joined the chain also costs nothing.
        secondLevel.ShouldBeGreaterThan(0);
        secondLevel.ShouldBeLessThanOrEqualTo(firstLevel);
    }

    // The state machine and the enumerator are built once per enumeration, not once per item: walking
    // more items through the same chain costs nothing extra.
    [Fact]
    public async Task Given_An_Async_Iterator_Stream_Chain_When_Enumerating_More_Items_Then_The_Cost_Does_Not_Grow_With_Them()
    {
        IStreamDispatcher staged = Build(o => o.AddStreamStage(typeof(IteratingStage), s => s.AsSingleton()));

        long shortWalk = await MeasureAsync(staged, items: 4);
        long longWalk = await MeasureAsync(staged, items: 64);

        longWalk.ShouldBe(shortWalk);
    }

    [Fact]
    public async Task Given_No_Dispatch_Cancellation_Token_When_Enumerating_Then_It_Allocates_Less_Than_A_Cancelable_Dispatch()
    {
        IStreamDispatcher dispatcher = Build();
        using var source = new CancellationTokenSource();

        long withoutToken = await MeasureAsync(dispatcher);
        long withToken = await MeasureAsync(dispatcher, cancellationToken: source.Token);

        withoutToken.ShouldBeLessThan(withToken);
    }

    [Fact]
    public async Task Given_A_Suspending_Stream_When_Enumerating_More_Items_Then_Allocation_Does_Not_Grow_With_Item_Count()
    {
        IStreamDispatcher dispatcher = Build();

        long shortWalk = await MeasureSuspendingAsync(dispatcher, items: 4);
        long longWalk = await MeasureSuspendingAsync(dispatcher, items: 64);

        longWalk.ShouldBe(shortWalk);
    }

    #region Helpers

    private static IStreamDispatcher Build(Action<RequestFlowOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddRequestFlow(o =>
        {
            o.RegisterHandlersFromAssemblyContaining<StreamChainAllocationTests>();
            configure?.Invoke(o);
        });

        return services.BuildServiceProvider().CreateScope().ServiceProvider
            .GetRequiredService<IStreamDispatcher>();
    }

    // GC.GetAllocatedBytesForCurrentThread counts this thread only, so the handler completes
    // synchronously and every level stays on the calling thread.
    private static async Task<long> MeasureAsync(
        IStreamDispatcher dispatcher, int items = 8, CancellationToken cancellationToken = default)
    {
        for (int i = 0; i < 64; i++)
        {
            await DrainAsync(dispatcher, items, cancellationToken);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        await DrainAsync(dispatcher, items, cancellationToken);

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static async Task DrainAsync(IStreamDispatcher dispatcher, int items, CancellationToken cancellationToken)
    {
        await foreach (int _ in dispatcher.Stream(new Ticks(items), cancellationToken))
        { }
    }

    private static async Task<long> MeasureSuspendingAsync(IStreamDispatcher dispatcher, int items)
    {
        for (int i = 0; i < 64; i++)
            await DrainSuspendingAsync(dispatcher, items);

        long before = GC.GetAllocatedBytesForCurrentThread();
        await DrainSuspendingAsync(dispatcher, items);

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static async Task DrainSuspendingAsync(IStreamDispatcher dispatcher, int items)
    {
        var request = new ManualSuspendingTicks(items);
        await using IAsyncEnumerator<int> enumerator = dispatcher.Stream(request).GetAsyncEnumerator();
        while (true)
        {
            ValueTask<bool> move = enumerator.MoveNextAsync();
            request.CompleteNext();
            if (!await move)
                break;
        }
    }

    public sealed record Ticks(int Count) : IStreamRequest<int>;

    public sealed class ManualSuspendingTicks(int count) : IStreamRequest<int>
    {
        private readonly ManualSuspendingEnumerator _enumerator = new(count);

        public IAsyncEnumerator<int> GetEnumerator() => _enumerator;

        public void CompleteNext() => _enumerator.CompleteNext();
    }

    public sealed class ManualSuspendingTicksHandler : IStreamRequestHandler<ManualSuspendingTicks, int>
    {
        public IAsyncEnumerable<int> Handle(ManualSuspendingTicks request, CancellationToken cancellationToken)
            => new ManualSuspendingSequence(request);
    }

    private sealed class ManualSuspendingSequence(ManualSuspendingTicks request) : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => request.GetEnumerator();
    }

    private sealed class ManualSuspendingEnumerator(int count)
        : IAsyncEnumerator<int>, System.Threading.Tasks.Sources.IValueTaskSource<bool>
    {
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _core;
        private int _remaining = count;

        public int Current { get; private set; }

        public ValueTask<bool> MoveNextAsync()
        {
            _core.Reset();
            return new ValueTask<bool>(this, _core.Version);
        }

        public void CompleteNext()
        {
            if (_remaining > 0)
            {
                Current = _remaining--;
                _core.SetResult(true);
            }
            else
            {
                _core.SetResult(false);
            }
        }

        public ValueTask DisposeAsync() => default;

        public bool GetResult(short token) => _core.GetResult(token);

        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    public sealed class TicksHandler : IStreamRequestHandler<Ticks, int>
    {
        // The one await completes synchronously, so the whole walk finishes on the calling thread
        // where GC.GetAllocatedBytesForCurrentThread can see it. A real suspension would move the
        // rest to a pool thread and the measurement would mean nothing.
        public async IAsyncEnumerable<int> Handle(
            Ticks request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;

            for (int i = 0; i < request.Count; i++)
            {
                yield return i;
            }
        }
    }

    // Returns next.Invoke(...) directly rather than iterating it, so this is not a state machine and
    // has no enumerator of its own.
    public sealed class PassThroughStage : IStreamRequestStage<Ticks, int>
    {
        public IAsyncEnumerable<int> Handle(
            Ticks request, StreamContinuation<int> next, CancellationToken cancellationToken)
            => next.Invoke(cancellationToken);
    }

    // The shape a real transforming or filtering stage takes: an async iterator that walks its
    // continuation with await foreach and yields its own items. Unlike PassThroughStage above, this
    // has a state machine and an enumerator of its own.
    public sealed class IteratingStage : IStreamRequestStage<Ticks, int>
    {
        public async IAsyncEnumerable<int> Handle(
            Ticks request, StreamContinuation<int> next, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (int item in next.Invoke(cancellationToken))
            {
                yield return item;
            }
        }
    }

    public sealed class SecondIteratingStage : IStreamRequestStage<Ticks, int>
    {
        public async IAsyncEnumerable<int> Handle(
            Ticks request, StreamContinuation<int> next, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (int item in next.Invoke(cancellationToken))
            {
                yield return item;
            }
        }
    }

    #endregion
}
#endif
