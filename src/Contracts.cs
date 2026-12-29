namespace Rag.Ingestion.Cleaning;

public enum OutcomeHandling
{
    ReadyForIndexing,
    QuarantinedForManualReview,
    BlockedByPolicy,
    /// <summary>A dependency was unavailable. Re-queue with a bounded retry count, then dead-letter.</summary>
    DeferredForRetry
}

public enum PrivacyCategory
{
    Email,
    Phone,
    PaymentCard,
    Iban,
    NationalOrTaxId,
    MedicalRecordOrPhi,
    PersonName,
    Address,
    CustomSecret
}

public enum PrivacyActionMode
{
    AuditOnly,
    Pseudonymize,
    Redact,
    QuarantineOnDetection
}

public sealed record PrivacyFinding(
    PrivacyCategory Category,
    int StartIndex,
    int Length,
    double Confidence,
    string DetectorName,
    string PolicyCode);

public sealed record PrivacyPolicy(
    string TenantId,
    string Jurisdiction,
    bool IsPhiRegulated,
    bool FailClosedOnDetectorError,
    PrivacyActionMode DefaultMode,
    IReadOnlyDictionary<PrivacyCategory, PrivacyActionMode> CategoryOverrides,
    double MinimumConfidence,
    IReadOnlySet<PrivacyCategory>? RequiredCategories = null);

public sealed record PrivacyScanResult(
    bool Succeeded,
    bool ShouldQuarantine,
    string ProtectedText,
    string? VaultCorrelationId,
    IReadOnlyList<PrivacyFinding> Findings,
    IReadOnlyList<string> Warnings,
    string? FailureReason,
    bool Retryable = false)
{
    public override string ToString() => $"PrivacyScanResult {{ {VaultCorrelationId}, succeeded = {Succeeded} }}";
}

/// <summary>Thrown by adapters for faults that operations can clear (expired token, sidecar not ready).</summary>
public sealed class TransientDependencyException(string message, Exception? inner = null) : Exception(message, inner);

public interface IPrivacyDetector
{
    string DetectorName { get; }

    /// <summary>Categories this detector can find. Used to refuse documents that nothing is able to check.</summary>
    IReadOnlyCollection<PrivacyCategory> CoveredCategories { get; }

    /// <summary>Returns findings with offsets expressed in UTF-16 code units of <paramref name="text"/>.</summary>
    Task<IReadOnlyList<PrivacyFinding>> DetectAsync(
        string text,
        PrivacyPolicy policy,
        CancellationToken cancellationToken);
}

public readonly record struct PseudonymRequest(PrivacyCategory Category, string RawValue)
{
    public override string ToString() => $"PseudonymRequest {{ {Category} }}";
}

public interface IPseudonymVault
{
    /// <summary>
    /// One token per request, in order. Deterministic per (tenant, category, value) so the same value always yields
    /// the same token.
    /// </summary>
    Task<IReadOnlyList<string>> GetOrCreateTokensAsync(
        string tenantId, IReadOnlyList<PseudonymRequest> values, CancellationToken cancellationToken);
}

public interface IPrivacyPolicyProvider
{
    Task<PrivacyPolicy> GetPolicyAsync(string tenantId, CancellationToken cancellationToken);
}

public interface IEnterprisePrivacyService
{
    /// <param name="forExternalModelEgress">
    /// True when the output leaves the trust boundary (hosted embedding/LLM call). Every category the policy
    /// would only audit is upgraded to Redact.
    /// </param>
    Task<PrivacyScanResult> ProtectTextAsync(
        string tenantId,
        string documentId,
        string versionId,
        string text,
        bool forExternalModelEgress,
        CancellationToken cancellationToken = default);
}

public sealed record ExtractedFilePackage(
    string FileId,
    string VersionTag,
    string TenantId,
    string OriginalFileName,
    string FileFormatLabel,
    string ExtractedTextWithMarkers,
    string? LayoutMapJson,
    double? OcrConfidence,
    int PageTotal,
    IReadOnlyDictionary<string, string>? ExtraNotes = null)
{
    /// <summary>Libraries log messages by calling ToString (Rebus does at Debug): never print content or file names.</summary>
    public override string ToString() => $"ExtractedFilePackage {{ {TenantId}/{FileId}/{VersionTag} }}";
}

public sealed record DocumentProfile(
    string? PrimaryLanguage,
    IReadOnlyDictionary<string, int> CharsByLanguage,
    int CharCount,
    double? OcrConfidence,
    double SuspectCharRatio);

public sealed record CleanupOutcome(
    OutcomeHandling Handling,
    string? TidiedText,
    DocumentProfile Profile,
    string? ContentSha256,
    string PipelineVersion,
    string? PrivacyVaultCorrelationId,
    IReadOnlyDictionary<PrivacyCategory, int> PrivacyFindingsByCategory,
    IReadOnlyList<string> RulesUsed,
    IReadOnlyList<string> NotesAndWarnings)
{
    public int PrivacyFindingCount => PrivacyFindingsByCategory.Values.Sum();

    public override string ToString() => $"CleanupOutcome {{ {Handling}, findings = {PrivacyFindingCount} }}";
}

public interface ICleanupManager
{
    Task<CleanupOutcome> CleanFileAsync(ExtractedFilePackage filePackage, CancellationToken cancellationToken = default);
}
