using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rag.Ingestion.Cleaning;

public sealed class CompositeEnterprisePrivacyService(
    IPrivacyPolicyProvider policyProvider,
    IEnumerable<IPrivacyDetector> detectors,
    IPseudonymVault pseudonymVault,
    IOptions<PrivacyOptions> optionsHolder,
    ILogger<CompositeEnterprisePrivacyService> logger) : IEnterprisePrivacyService
{
    private readonly PrivacyOptions _o = optionsHolder.Value;

    public async Task<PrivacyScanResult> ProtectTextAsync(
        string tenantId,
        string documentId,
        string versionId,
        string text,
        bool forExternalModelEgress,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var correlationId = $"priv-{documentId}-{versionId}-{Guid.NewGuid():N}";
        var warnings = new List<string>();

        if (string.IsNullOrEmpty(text))
            return new PrivacyScanResult(true, false, string.Empty, correlationId, [], warnings, null);

        var detectorList = detectors.ToList();
        if (detectorList.Count == 0)
        {
            logger.LogError("No privacy detectors are registered; refusing to pass text through unscanned.");
            return Quarantine(correlationId, [], ["no_privacy_detectors_registered"], "no_privacy_detectors_registered");
        }

        PrivacyPolicy policy;
        try
        {
            policy = await policyProvider.GetPolicyAsync(tenantId, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Privacy policy load failed for tenant {TenantId}; failing closed.", tenantId);
            return Quarantine(correlationId, [], ["policy_load_failed"], "policy_load_failed", retryable: IsTransient(ex));
        }

        // "No findings" means nothing if no detector is able to find the category in the first place.
        var required = new HashSet<PrivacyCategory>(policy.RequiredCategories ?? new HashSet<PrivacyCategory>());
        if (policy.IsPhiRegulated) required.Add(PrivacyCategory.MedicalRecordOrPhi);
        required.ExceptWith(detectorList.SelectMany(d => d.CoveredCategories));
        if (required.Count > 0)
        {
            var missing = required.Order().Select(c => $"detector_coverage_missing:{c}").ToList();
            logger.LogError("Policy for tenant {TenantId} requires categories no detector covers: {Missing}", tenantId, string.Join(',', required));
            return Quarantine(correlationId, [], missing, "detector_coverage_missing");
        }

        var findings = new List<PrivacyFinding>();
        var detectorFailed = false;
        var allTransient = true;

        foreach (var detector in detectorList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var detected = await detector.DetectAsync(text, policy, cancellationToken);
                findings.AddRange(detected.Where(f =>
                    f.Confidence >= policy.MinimumConfidence &&
                    f.StartIndex >= 0 && f.Length > 0 && f.StartIndex + f.Length <= text.Length));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                detectorFailed = true;
                allTransient &= IsTransient(ex);
                warnings.Add($"detector_failed:{detector.DetectorName}");
                logger.LogWarning(ex, "Privacy detector {Detector} failed for {DocumentId}", detector.DetectorName, documentId);
            }
        }

        if (detectorFailed && (_o.ForceFailClosed || policy.FailClosedOnDetectorError || policy.IsPhiRegulated))
            return Quarantine(correlationId, findings, warnings, "detector_failure_fail_closed", retryable: allTransient);

        var decisions = MergeOverlaps(findings, f => ResolveMode(f, policy, forExternalModelEgress));
        var accepted = decisions.Select(d => d.Finding).ToList();

        // Decide before touching the vault: a quarantined document must not mint pseudonym tokens.
        if (decisions.Any(d => d.Mode == PrivacyActionMode.QuarantineOnDetection))
            return Quarantine(correlationId, accepted, warnings, "quarantine_policy", succeeded: true);

        Dictionary<PseudonymRequest, string> tokens;
        try
        {
            tokens = await ResolveTokensAsync(tenantId, text, decisions, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Pseudonym vault failed for {DocumentId}; failing closed.", documentId);
            warnings.Add("pseudonym_vault_failed");
            return Quarantine(correlationId, accepted, warnings, "pseudonym_vault_failure", retryable: IsTransient(ex));
        }

        var sb = new StringBuilder(text.Length + 128);
        var cursor = 0;
        foreach (var (finding, mode) in decisions)
        {
            if (finding.StartIndex > cursor) sb.Append(text, cursor, finding.StartIndex - cursor);

            switch (mode)
            {
                case PrivacyActionMode.AuditOnly:
                    sb.Append(text, finding.StartIndex, finding.Length);
                    break;
                case PrivacyActionMode.Pseudonymize:
                    sb.Append(tokens[new(finding.Category, text.Substring(finding.StartIndex, finding.Length))]);
                    break;
                default:
                    sb.Append("[REDACTED:").Append(finding.Category).Append(']');
                    break;
            }

            cursor = finding.StartIndex + finding.Length;
        }

        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);

        return new PrivacyScanResult(true, false, sb.ToString(), correlationId, accepted, warnings, null);
    }

    private static PrivacyScanResult Quarantine(
        string correlationId,
        IReadOnlyList<PrivacyFinding> findings,
        IReadOnlyList<string> warnings,
        string reason,
        bool succeeded = false,
        bool retryable = false) =>
        new(succeeded, true, string.Empty, correlationId, findings, warnings, reason, retryable);

    /// <summary>Outages and throttling heal by themselves; bad configuration and bad responses do not.</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        // Derives from TimeoutException, but the same text will time out again: a human has to look.
        System.Text.RegularExpressions.RegexMatchTimeoutException => false,
        HttpRequestException { StatusCode: { } status } => (int)status is 408 or 429 or >= 500,
        HttpRequestException or TimeoutException or OperationCanceledException or TransientDependencyException => true,
        AggregateException a => a.InnerExceptions.All(IsTransient),
        _ => ex.GetType().Namespace?.StartsWith("Polly", StringComparison.Ordinal) == true
    };

    private static PrivacyActionMode ResolveMode(PrivacyFinding finding, PrivacyPolicy policy, bool egress)
    {
        var mode = policy.CategoryOverrides.TryGetValue(finding.Category, out var overrideMode)
            ? overrideMode
            : policy.DefaultMode;

        // Nothing "audit only" may cross the trust boundary, whatever the category.
        return egress && mode == PrivacyActionMode.AuditOnly ? PrivacyActionMode.Redact : mode;
    }

    private async Task<Dictionary<PseudonymRequest, string>> ResolveTokensAsync(
        string tenantId,
        string text,
        List<(PrivacyFinding Finding, PrivacyActionMode Mode)> decisions,
        CancellationToken cancellationToken)
    {
        var distinct = decisions
            .Where(d => d.Mode == PrivacyActionMode.Pseudonymize)
            .Select(d => new PseudonymRequest(d.Finding.Category, text.Substring(d.Finding.StartIndex, d.Finding.Length)))
            .Distinct()
            .ToList();
        if (distinct.Count == 0) return [];

        var tokens = await pseudonymVault.GetOrCreateTokensAsync(tenantId, distinct, cancellationToken);
        if (tokens.Count != distinct.Count) throw new InvalidDataException("The vault returned the wrong number of tokens.");
        return distinct.Zip(tokens).ToDictionary(p => p.First, p => p.Second);
    }

    /// <summary>
    /// Merges overlapping findings into their union, so no detected character is ever left in clear, and applies the
    /// strictest action of any member. The label comes from that strictest, most confident member.
    /// </summary>
    public static List<(PrivacyFinding Finding, PrivacyActionMode Mode)> MergeOverlaps(
        IEnumerable<PrivacyFinding> findings, Func<PrivacyFinding, PrivacyActionMode> modeOf)
    {
        var merged = new List<(PrivacyFinding Finding, PrivacyActionMode Mode)>();
        foreach (var next in findings.OrderBy(f => f.StartIndex).ThenByDescending(f => f.Length))
        {
            var mode = modeOf(next);
            if (merged.Count == 0 || next.StartIndex >= End(merged[^1].Finding))
            {
                merged.Add((next, mode));
                continue;
            }

            var (current, currentMode) = merged[^1];
            var nextWins = Strictness(mode) > Strictness(currentMode) ||
                           (mode == currentMode && next.Confidence > current.Confidence);
            var label = nextWins ? next : current;
            var length = Math.Max(End(current), End(next)) - current.StartIndex;
            merged[^1] = (label with { StartIndex = current.StartIndex, Length = length }, nextWins ? mode : currentMode);
        }

        return merged;

        static int End(PrivacyFinding f) => f.StartIndex + f.Length;
    }

    private static int Strictness(PrivacyActionMode mode) => mode switch
    {
        PrivacyActionMode.QuarantineOnDetection => 3,
        PrivacyActionMode.Redact => 2,
        PrivacyActionMode.Pseudonymize => 1,
        _ => 0
    };
}
