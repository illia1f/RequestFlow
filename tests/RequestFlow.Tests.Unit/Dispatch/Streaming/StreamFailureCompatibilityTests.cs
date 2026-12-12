using Microsoft.Extensions.DependencyInjection;

namespace RequestFlow.Tests.Unit;

public sealed class StreamFailureCompatibilityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Given_Move_Next_Faulted_With_Cancellation_When_Enumerating_Then_The_Outer_Move_Is_Canceled_And_Disposes_The_Inner(
        bool dispatchToken, bool failsLater)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        source.Cancel();
        var failure = new OperationCanceledException(source.Token);
        var request = new Pending();
        if (!failsLater)
            request.Completion.SetException(failure);
        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        if (failsLater)
        {
            move.IsCompleted.ShouldBeFalse();
            request.Completion.SetException(failure);
        }

        await Should.ThrowAsync<OperationCanceledException>(() => move);
        move.IsCanceled.ShouldBeTrue();
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_Move_Next_Faulted_With_Cancellation_When_Awaiting_The_Value_Task_Then_The_Original_Exception_And_Token_Are_Preserved(bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        source.Cancel();
        var failure = new OperationCanceledException(source.Token);
        var request = new Pending();
        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        ValueTask<bool> move = enumerator.MoveNextAsync();
        request.Completion.SetException(failure);

        OperationCanceledException? exception = null;
        try { await move; }
        catch (OperationCanceledException caught) { exception = caught; }
        exception.ShouldBeSameAs(failure);
        exception!.CancellationToken.ShouldBe(source.Token);
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_A_Stream_Disposed_After_One_Item_When_Stopping_Early_Then_The_Inner_Enumerator_Is_Disposed(bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var request = new Pending();
        request.Completion.SetResult(true);
        IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.ShouldBe(7);
        await enumerator.DisposeAsync();

        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_An_Inner_Enumerator_With_A_Counting_Current_Getter_When_Reading_Current_Multiple_Times_Then_Inner_Current_Is_Read_Once_Per_Move(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var request = new Scripted(
            moves: [() => new ValueTask<bool>(true), () => new ValueTask<bool>(false)],
            currentFactory: index => index * 10);

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.ShouldBe(10);
        enumerator.Current.ShouldBe(10);
        enumerator.Current.ShouldBe(10);
        request.CurrentReads.ShouldBe(1);
        (await enumerator.MoveNextAsync()).ShouldBeFalse();
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Given_An_Inner_Enumerator_Whose_Current_Getter_Throws_When_Moving_Next_Then_Move_Faults_And_Disposes_Inner(
        bool dispatchToken, bool pendingMove)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>();
        var currentFailure = new InvalidOperationException("current failed");
        var request = new Scripted(
            moves: [() => pendingMove ? new ValueTask<bool>(completion.Task) : new ValueTask<bool>(true)],
            currentFactory: _ => throw currentFailure);

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        ValueTask<bool> move = enumerator.MoveNextAsync();
        if (pendingMove)
        {
            move.IsCompleted.ShouldBeFalse();
            completion.SetResult(true);
        }

        InvalidOperationException caught = await Should.ThrowAsync<InvalidOperationException>(async () => await move);
        caught.ShouldBeSameAs(currentFailure);
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_A_Synchronous_Stream_Mutating_Ambient_Context_When_Moving_Next_And_Disposing_Then_Caller_Context_Is_Restored(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var ambient = new AsyncLocal<string?>();
        var callerSyncContext = new SynchronizationContext();
        var poisonedSyncContext = new SynchronizationContext();
        SynchronizationContext? originalSyncContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(callerSyncContext);
        try
        {
            ambient.Value = "caller";
            var request = new ContextMutating(ambient, poisonedSyncContext);
            IAsyncEnumerator<int> enumerator = dispatcher
                .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

            ValueTask<bool> firstMove = enumerator.MoveNextAsync();
            ambient.Value.ShouldBe("caller");
            SynchronizationContext.Current.ShouldBeSameAs(callerSyncContext);
            (await firstMove).ShouldBeTrue();
            enumerator.Current.ShouldBe(1);

            ValueTask<bool> secondMove = enumerator.MoveNextAsync();
            ambient.Value.ShouldBe("caller");
            SynchronizationContext.Current.ShouldBeSameAs(callerSyncContext);
            (await secondMove).ShouldBeTrue();
            enumerator.Current.ShouldBe(2);

            ValueTask dispose = enumerator.DisposeAsync();
            ambient.Value.ShouldBe("caller");
            SynchronizationContext.Current.ShouldBeSameAs(callerSyncContext);
            await dispose;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalSyncContext);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Given_An_Inner_Enumerator_With_Pending_Dispose_When_Terminating_Then_Move_Completes_Only_After_Disposal(
        bool dispatchToken, bool faults, bool pendingMove)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var moveCompletion = new TaskCompletionSource<bool>();
        var disposeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var moveFailure = new InvalidOperationException("move failed");
        var request = new Scripted(
            moves:
            [
                () => pendingMove
                    ? new ValueTask<bool>(moveCompletion.Task)
                    : faults
                        ? throw moveFailure
                        : new ValueTask<bool>(false),
            ],
            disposeFactory: () =>
            {
                disposeStarted.TrySetResult(true);
                return new ValueTask(disposeCompletion.Task);
            });

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        if (pendingMove)
        {
            move.IsCompleted.ShouldBeFalse();
            if (faults)
                moveCompletion.SetException(moveFailure);
            else
                moveCompletion.SetResult(false);
        }

        await disposeStarted.Task;
        request.Disposals.ShouldBe(1);
        move.IsCompleted.ShouldBeFalse();

        disposeCompletion.SetResult(true);

        if (faults)
        {
            InvalidOperationException caught = await Should.ThrowAsync<InvalidOperationException>(() => move);
            caught.ShouldBeSameAs(moveFailure);
        }
        else
        {
            (await move).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Given_Both_Move_And_Dispose_Fail_When_Enumerating_Then_The_Disposal_Exception_Wins(
        bool dispatchToken, bool pendingMove, bool pendingDispose)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var moveCompletion = new TaskCompletionSource<bool>();
        var disposeCompletion = new TaskCompletionSource<bool>();
        var moveFailure = new InvalidOperationException("move failed");
        var disposeFailure = new ApplicationException("dispose failed");
        var request = new Scripted(
            moves: [() => pendingMove ? new ValueTask<bool>(moveCompletion.Task) : throw moveFailure],
            disposeFactory: () => pendingDispose ? new ValueTask(disposeCompletion.Task) : throw disposeFailure);

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        if (pendingMove)
            moveCompletion.SetException(moveFailure);

        if (pendingDispose)
        {
            move.IsCompleted.ShouldBeFalse();
            disposeCompletion.SetException(disposeFailure);
        }

        ApplicationException caught = await Should.ThrowAsync<ApplicationException>(() => move);
        caught.ShouldBeSameAs(disposeFailure);
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, SyncThrowSite.Handle, false)]
    [InlineData(false, SyncThrowSite.Handle, true)]
    [InlineData(false, SyncThrowSite.GetAsyncEnumerator, false)]
    [InlineData(false, SyncThrowSite.GetAsyncEnumerator, true)]
    [InlineData(false, SyncThrowSite.MoveNext, false)]
    [InlineData(false, SyncThrowSite.MoveNext, true)]
    [InlineData(true, SyncThrowSite.Handle, false)]
    [InlineData(true, SyncThrowSite.Handle, true)]
    [InlineData(true, SyncThrowSite.GetAsyncEnumerator, false)]
    [InlineData(true, SyncThrowSite.GetAsyncEnumerator, true)]
    [InlineData(true, SyncThrowSite.MoveNext, false)]
    [InlineData(true, SyncThrowSite.MoveNext, true)]
    public async Task Given_A_Synchronous_Exception_At_Any_Stream_Boundary_When_Moving_Next_Then_Move_Returns_Faulted_Or_Canceled(
        bool dispatchToken, SyncThrowSite site, bool isCancellation)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        source.Cancel();
        Exception expected = isCancellation
            ? new OperationCanceledException(source.Token)
            : new InvalidOperationException("sync boom");
        var request = new Scripted(
            moves: [() => site == SyncThrowSite.MoveNext ? throw expected : new ValueTask<bool>(false)],
            onHandle: site == SyncThrowSite.Handle ? () => throw expected : null,
            onGetEnumerator: site == SyncThrowSite.GetAsyncEnumerator ? () => throw expected : null);

        IAsyncEnumerable<int> stream = dispatcher.Stream(
            request, dispatchToken ? source.Token : CancellationToken.None);

        await using (IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator())
        {
            ValueTask<bool> directMove = enumerator.MoveNextAsync();
            Exception? caught = null;
            try { await directMove; }
            catch (Exception ex) { caught = ex; }

            caught.ShouldBeSameAs(expected);
            if (isCancellation)
                ((OperationCanceledException)caught!).CancellationToken.ShouldBe(source.Token);
        }

        request.Disposals.ShouldBe(site == SyncThrowSite.MoveNext ? 1 : 0);

        await using (IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator())
        {
            Task<bool> taskMove = enumerator.MoveNextAsync().AsTask();
            try { await taskMove; }
            catch (Exception) { }

            taskMove.IsCanceled.ShouldBe(isCancellation);
            taskMove.IsFaulted.ShouldBe(!isCancellation);
        }

        request.Disposals.ShouldBe(site == SyncThrowSite.MoveNext ? 2 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_A_Stream_With_Mixed_Synchronous_And_Suspending_Items_When_Enumerated_Sequentially_And_Concurrently_Then_All_Items_Are_Yielded(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        IAsyncEnumerable<int> stream = dispatcher.Stream(
            new MixedSequence(), dispatchToken ? source.Token : CancellationToken.None);

        List<int> first = await stream.CollectAsync();
        List<int> second = await stream.CollectAsync();

        await using IAsyncEnumerator<int> left = stream.GetAsyncEnumerator();
        await using IAsyncEnumerator<int> right = stream.GetAsyncEnumerator();
        List<int> leftItems = [];
        List<int> rightItems = [];
        while (await left.MoveNextAsync())
        {
            leftItems.Add(left.Current);
            if (await right.MoveNextAsync())
                rightItems.Add(right.Current);
        }

        while (await right.MoveNextAsync())
            rightItems.Add(right.Current);

        first.ShouldBe([1, 2, 3, 4]);
        second.ShouldBe([1, 2, 3, 4]);
        leftItems.ShouldBe([1, 2, 3, 4]);
        rightItems.ShouldBe([1, 2, 3, 4]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_An_Enumerator_Disposed_Twice_When_Moving_Again_Then_Inner_Disposes_Once_And_Move_Returns_False(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var request = new Scripted(
            moves: [() => new ValueTask<bool>(true), () => new ValueTask<bool>(true)],
            currentFactory: index => index);

        IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        await enumerator.DisposeAsync();
        await enumerator.DisposeAsync();

        request.Disposals.ShouldBe(1);
        (await enumerator.MoveNextAsync()).ShouldBeFalse();
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Given_A_Suspended_Stream_Move_When_Resuming_Then_Current_And_Terminal_Dispose_See_The_Callers_Execution_Context(
        bool dispatchToken, bool hasItem)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var ambient = new AsyncLocal<string?>();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? observed = null;
        var request = new Scripted(
            moves: [() => new ValueTask<bool>(completion.Task)],
            currentFactory: _ =>
            {
                observed = ambient.Value;
                return 1;
            },
            disposeFactory: () =>
            {
                if (!hasItem)
                    observed = ambient.Value;

                return default;
            });

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        ambient.Value = "caller";
        ValueTask<bool> move = enumerator.MoveNextAsync();
        move.IsCompleted.ShouldBeFalse();

        ambient.Value = "producer";
        completion.SetResult(hasItem);
        (await move).ShouldBe(hasItem);

        observed.ShouldBe("caller");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_A_Suspended_Move_When_Disposing_Concurrently_Then_Dispose_Throws_Not_Supported_And_The_Move_Still_Completes_And_Disposes_Later(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new Scripted(
            moves: [() => new ValueTask<bool>(completion.Task), () => new ValueTask<bool>(false)],
            currentFactory: _ => 42);

        IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        ValueTask<bool> move = enumerator.MoveNextAsync();
        move.IsCompleted.ShouldBeFalse();

        await Should.ThrowAsync<NotSupportedException>(async () => await enumerator.DisposeAsync());
        request.Disposals.ShouldBe(0);

        completion.SetResult(true);
        (await move).ShouldBeTrue();
        enumerator.Current.ShouldBe(42);

        await enumerator.DisposeAsync();
        request.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_An_Unclaimed_Stream_Cast_To_Enumerator_When_Moving_Next_Then_Returns_False_Without_Starting_The_Handler(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        int started = 0;
        var request = new Scripted(
            moves: [() => new ValueTask<bool>(true)],
            onHandle: () => started++);

        IAsyncEnumerable<int> stream = dispatcher.Stream(
            request, dispatchToken ? source.Token : CancellationToken.None);

        if (stream is IAsyncEnumerator<int> enumerator)
            (await enumerator.MoveNextAsync()).ShouldBeFalse();

        started.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_Suspended_Final_Move_And_Suspended_Dispose_When_Completing_Then_Dispose_Continuation_Sees_The_Callers_Execution_Context(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        var ambient = new AsyncLocal<string?>();
        var moveCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeSource = new ContextCheckingDisposeSource(ambient);
        var request = new Scripted(
            moves: [() => new ValueTask<bool>(moveCompletion.Task)],
            disposeFactory: () =>
            {
                disposeStarted.TrySetResult(true);
                return disposeSource.AsValueTask();
            });

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        ambient.Value = "caller";
        ValueTask<bool> move = enumerator.MoveNextAsync();
        move.IsCompleted.ShouldBeFalse();

        ambient.Value = "producer";
        moveCompletion.SetResult(false);
        await disposeStarted.Task;
        await disposeSource.ContinuationRegistered;
        disposeSource.Complete();

        (await move).ShouldBeFalse();
        disposeSource.ObservedAmbient.ShouldBe("caller");
    }

#if NETFRAMEWORK
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_Synchronous_Cancellation_When_Awaiting_AsTask_On_NetFramework_Then_Throws_Task_Canceled_Exception(
        bool dispatchToken)
    {
        using ServiceProvider provider = Build();
        using IServiceScope scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var source = new CancellationTokenSource();
        source.Cancel();
        var request = new Scripted(
            moves: [() => throw new OperationCanceledException(source.Token)]);

        await using IAsyncEnumerator<int> enumerator = dispatcher
            .Stream(request, dispatchToken ? source.Token : CancellationToken.None).GetAsyncEnumerator();

        Task<bool> move = enumerator.MoveNextAsync().AsTask();

        Exception? caught = null;
        try { await move; }
        catch (Exception ex) { caught = ex; }

        caught.ShouldNotBeNull();
        caught.GetType().ShouldBe(typeof(TaskCanceledException));
        move.IsCanceled.ShouldBeTrue();
    }
#endif

    #region Helpers

    public enum SyncThrowSite
    {
        Handle,
        GetAsyncEnumerator,
        MoveNext,
    }

    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddRequestFlow(options => options
            .WithScopedHandlers()
            .AddHandler<PendingHandler>()
            .AddHandler<ScriptedHandler>()
            .AddHandler<ContextMutatingHandler>()
            .AddHandler<MixedSequenceHandler>());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    public sealed class Pending : IStreamRequest<int>
    {
        public TaskCompletionSource<bool> Completion { get; } = new();
        public int Disposals { get; set; }
    }

    public sealed class PendingHandler : IStreamRequestHandler<Pending, int>
    {
        public IAsyncEnumerable<int> Handle(Pending request, CancellationToken cancellationToken)
            => new PendingSequence(request);
    }

    private sealed class PendingSequence(Pending request) : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new PendingEnumerator(request);
    }

    private sealed class PendingEnumerator(Pending request) : IAsyncEnumerator<int>
    {
        public int Current => 7;

        public ValueTask<bool> MoveNextAsync() => new(request.Completion.Task);

        public ValueTask DisposeAsync()
        {
            request.Disposals++;
            return default;
        }
    }

    public sealed class Scripted(
        Func<ValueTask<bool>>[] moves,
        Func<int, int>? currentFactory = null,
        Func<ValueTask>? disposeFactory = null,
        Action? onHandle = null,
        Action? onGetEnumerator = null) : IStreamRequest<int>
    {
        public Func<ValueTask<bool>>[] Moves { get; } = moves;
        public Func<int, int>? CurrentFactory { get; } = currentFactory;
        public Func<ValueTask>? DisposeFactory { get; } = disposeFactory;
        public Action? OnHandle { get; } = onHandle;
        public Action? OnGetEnumerator { get; } = onGetEnumerator;
        public int CurrentReads { get; set; }
        public int Disposals { get; set; }
    }

    public sealed class ScriptedHandler : IStreamRequestHandler<Scripted, int>
    {
        public IAsyncEnumerable<int> Handle(Scripted request, CancellationToken cancellationToken)
        {
            request.OnHandle?.Invoke();
            return new ScriptedSequence(request);
        }
    }

    private sealed class ScriptedSequence(Scripted request) : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            request.OnGetEnumerator?.Invoke();
            return new ScriptedEnumerator(request);
        }
    }

    private sealed class ScriptedEnumerator(Scripted request) : IAsyncEnumerator<int>
    {
        private int _index;

        public int Current
        {
            get
            {
                request.CurrentReads++;
                return request.CurrentFactory is not null ? request.CurrentFactory(_index) : _index;
            }
        }

        public ValueTask<bool> MoveNextAsync()
        {
            if (_index >= request.Moves.Length)
                return new ValueTask<bool>(false);

            Func<ValueTask<bool>> step = request.Moves[_index++];
            return step();
        }

        public ValueTask DisposeAsync()
        {
            request.Disposals++;
            return request.DisposeFactory is not null ? request.DisposeFactory() : default;
        }
    }

    public sealed class ContextMutating(
        AsyncLocal<string?> ambient, SynchronizationContext poisonedSyncContext) : IStreamRequest<int>
    {
        public AsyncLocal<string?> Ambient { get; } = ambient;
        public SynchronizationContext PoisonedSyncContext { get; } = poisonedSyncContext;
    }

    public sealed class ContextMutatingHandler : IStreamRequestHandler<ContextMutating, int>
    {
        public IAsyncEnumerable<int> Handle(ContextMutating request, CancellationToken cancellationToken)
        {
            request.Ambient.Value = "handle";
            SynchronizationContext.SetSynchronizationContext(request.PoisonedSyncContext);
            return new ContextMutatingSequence(request);
        }
    }

    private sealed class ContextMutatingSequence(ContextMutating request) : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            request.Ambient.Value = "get-enumerator";
            SynchronizationContext.SetSynchronizationContext(request.PoisonedSyncContext);
            return new ContextMutatingEnumerator(request);
        }
    }

    private sealed class ContextMutatingEnumerator(ContextMutating request) : IAsyncEnumerator<int>
    {
        private int _count;

        public int Current
        {
            get
            {
                request.Ambient.Value = "current";
                SynchronizationContext.SetSynchronizationContext(request.PoisonedSyncContext);
                return _count;
            }
        }

        public ValueTask<bool> MoveNextAsync()
        {
            request.Ambient.Value = "move-next";
            SynchronizationContext.SetSynchronizationContext(request.PoisonedSyncContext);
            _count++;
            return new ValueTask<bool>(_count <= 2);
        }

        public ValueTask DisposeAsync()
        {
            request.Ambient.Value = "dispose";
            SynchronizationContext.SetSynchronizationContext(request.PoisonedSyncContext);
            return default;
        }
    }

    public sealed record MixedSequence : IStreamRequest<int>;

    public sealed class MixedSequenceHandler : IStreamRequestHandler<MixedSequence, int>
    {
        public IAsyncEnumerable<int> Handle(MixedSequence request, CancellationToken cancellationToken)
            => new MixedEnumerable();
    }

    private sealed class MixedEnumerable : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new MixedEnumerator();
    }

    private sealed class MixedEnumerator : IAsyncEnumerator<int>
    {
        private int _step;

        public int Current => _step;

        public ValueTask<bool> MoveNextAsync()
        {
            _step++;
            return _step switch
            {
                1 => new ValueTask<bool>(true),
                2 => YieldAsync(),
                3 => new ValueTask<bool>(true),
                4 => YieldAsync(),
                _ => new ValueTask<bool>(false),
            };
        }

        public ValueTask DisposeAsync() => default;

        private static async ValueTask<bool> YieldAsync()
        {
            await Task.Yield();
            return true;
        }
    }

    private sealed class ContextCheckingDisposeSource(AsyncLocal<string?> ambient)
        : System.Threading.Tasks.Sources.IValueTaskSource
    {
        private readonly TaskCompletionSource<bool> _continuationRegistered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public Task ContinuationRegistered => _continuationRegistered.Task;
        public string? ObservedAmbient { get; private set; }

        public ValueTask AsValueTask() => new(this, _core.Version);

        public void Complete() => _core.SetResult(true);

        public void GetResult(short token)
        {
            ObservedAmbient = ambient.Value;
            _core.GetResult(token);
        }

        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            _continuationRegistered.TrySetResult(true);
        }
    }

    #endregion
}
