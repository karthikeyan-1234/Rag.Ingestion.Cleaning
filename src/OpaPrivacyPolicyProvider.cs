using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.Ingestion.Cleaning;

public sealed class OpaOptions
{
    /// <summary>An OPA sidecar on loopback by default.</summary>
    [Required]
    public Uri Address { get; init; } = new("http://127.0.0.1:8181/");

    public bool AllowPlaintext { get; init; }

    public string DecisionPath { get; init; } = "v1/data/rag/privacy/policy";
}

/// <summary>
/// Tenant policy is data and Rego held in Git, tested with "opa test" and served by Open Policy Agent. This class only
/// calls OPA's Data API. An undefined decision (unknown tenant) or a document that does not match exactly throws.
/// </summary>
public sealed class OpaPrivacyPolicyProvider(HttpClient httpClient, Microsoft.Extensions.Options.IOptions<OpaOptions> options)
    : IPrivacyPolicyProvider
{
    /// <summary>
    /// Presidio's PhoneRecognizer scores a match 0.4 when no context word is nearby. A higher threshold would
    /// silently leave those numbers in clear, so it is refused.
    /// </summary>
    public const double MaxMinimumConfidence = 0.4;

    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    public async Task<PrivacyPolicy> GetPolicyAsync(string tenantId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            options.Value.DecisionPath, new { input = new { tenant = tenantId } }, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<Envelope>(cancellationToken)
                   ?? throw new InvalidDataException("OPA returned an empty body.");
        if (body.Result is not { ValueKind: JsonValueKind.Object } result)
            throw new KeyNotFoundException($"No privacy policy is defined for tenant '{tenantId}'.");

        var p = result.Deserialize<Decision>(Strict)!;
        if (p.MinimumConfidence is < 0 or > MaxMinimumConfidence)
            throw new InvalidDataException($"minimumConfidence must be between 0 and {MaxMinimumConfidence}.");

        return new PrivacyPolicy(tenantId, p.Jurisdiction, p.IsPhiRegulated, p.FailClosedOnDetectorError, p.DefaultMode,
            p.CategoryOverrides ?? [], p.MinimumConfidence, (p.RequiredCategories ?? []).ToHashSet());
    }

    private sealed record Envelope([property: JsonPropertyName("result")] JsonElement? Result);

    private sealed class Decision
    {
        public required string Jurisdiction { get; init; }
        public required bool IsPhiRegulated { get; init; }
        public required bool FailClosedOnDetectorError { get; init; }
        public required PrivacyActionMode DefaultMode { get; init; }
        public required double MinimumConfidence { get; init; }
        public Dictionary<PrivacyCategory, PrivacyActionMode>? CategoryOverrides { get; init; }
        public PrivacyCategory[]? RequiredCategories { get; init; }
    }
}
