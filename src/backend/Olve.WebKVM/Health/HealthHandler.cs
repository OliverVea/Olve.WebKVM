using Olve.WebKVM.Contract;
using Olve.TypeSpec;

namespace Olve.WebKVM.Health;

[OperationHandler]
public sealed class HealthHandler : IHealthGetHandler
{
    public Task<HealthGetResponse> HandleAsync(HealthGetRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<HealthGetResponse>(new HealthGetResponse.Ok());
}
