using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Rag.Ingestion.Cleaning;

/// <summary>Stops host start-up, with a readable message, when a caller-supplied dependency is missing.</summary>
internal sealed class RequiredServicesCheck(IServiceProviderIsService registered) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var missing = new[] { typeof(IPrivacyPolicyProvider), typeof(IPseudonymVault) }
            .Where(t => !registered.IsService(t)).Select(t => t.Name).ToList();
        return missing.Count == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException($"AddCleanupStage requires these registrations: {string.Join(", ", missing)}.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
