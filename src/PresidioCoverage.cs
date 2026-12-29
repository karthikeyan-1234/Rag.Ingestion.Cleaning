using System.Collections.Concurrent;
using System.Net.Http.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Rag.Ingestion.Cleaning;

/// <summary>
/// Declared coverage is only a claim: a registry file that failed to load, a removed recognizer or an old image would
/// all return "no findings". This asks the analyzer what it supports (GET /supportedentities) and caches success only.
/// </summary>
public sealed class PresidioCoverage(IOptions<PresidioOptions> options, TimeProvider? clock = null)
{
    private readonly PresidioOptions _o = options.Value;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _verified = new(StringComparer.Ordinal);

    public async Task EnsureAsync(HttpClient client, string language, CancellationToken cancellationToken)
    {
        if (!_o.VerifyCoverage || _verified.TryGetValue(language, out var until) && until > _clock.GetUtcNow()) return;

        var supported = await client.GetFromJsonAsync<string[]>(
            $"supportedentities?language={Uri.EscapeDataString(language)}", cancellationToken) ?? [];

        var missing = (_o.CoveredCategories ?? [.. PresidioOptions.ShippedCoverage])
            .Where(category => !_o.EntityMap.Any(m => m.Value == category && supported.Contains(m.Key, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count > 0)
            throw new TransientDependencyException(
                $"Presidio has no recognizer for {string.Join(", ", missing)} in language '{language}'. Check its registry file.");

        _verified[language] = _clock.GetUtcNow().AddSeconds(_o.CoverageCacheSeconds);
    }
}

/// <summary>Readiness probe: keeps a mis-deployed analyzer out of rotation before documents reach it.</summary>
public sealed class PresidioCoverageHealthCheck(IHttpClientFactory clients, PresidioCoverage coverage, IOptions<PresidioOptions> options)
    : IHealthCheck
{
    public const string ClientName = "presidio-health";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = clients.CreateClient(ClientName);
            foreach (var language in new[] { options.Value.ArabicScriptLanguage, options.Value.LatinScriptLanguage })
                if (!string.IsNullOrWhiteSpace(language))
                    await coverage.EnsureAsync(client, language, cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, ex.Message, ex);
        }
    }
}
