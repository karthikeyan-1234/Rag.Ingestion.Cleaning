using Microsoft.Extensions.Diagnostics.HealthChecks;
using VaultSharp;

namespace Rag.Ingestion.Cleaning;

/// <summary>Readiness: the agent is reachable and OpenBao behind it is initialised and unsealed.</summary>
public sealed class OpenBaoHealthCheck(IVaultClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await client.V1.System.GetHealthStatusAsync().WaitAsync(cancellationToken);
            return status is { Initialized: true, Sealed: false }
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(context.Registration.FailureStatus, "OpenBao is sealed or not initialised.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "OpenBao is unreachable.", ex);
        }
    }
}
