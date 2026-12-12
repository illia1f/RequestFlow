using System;
using System.Threading;
using System.Threading.Tasks;

namespace RequestFlow;

internal sealed class ValueRequestPlan<TRequest, TResponse> : ValueRequestPlan<TResponse>
    where TRequest : IValueRequest<TResponse>
{
    public override ValueTask<TResponse> ExecuteAsync(
        object request,
        IServiceProvider services,
        CancellationToken cancellationToken)
        => ValueLevelFactory.InvokeHandler<TRequest, TResponse>(request, services, cancellationToken);
}
