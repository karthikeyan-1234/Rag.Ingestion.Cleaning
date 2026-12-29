using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rag.Ingestion.Cleaning;

/// <summary>
/// Post-extraction guard stage: sanitize, gate quality, detect language, protect PII, emit a profile.
/// Layout cleanup (headers/footers, hyphenation, reading order, tables) is owned by the Docling stage upstream.
/// </summary>
public sealed class CleanupManager : ICleanupManager
{
    public static readonly ActivitySource TraceSource = new("Rag.Ingestion.CleanStage");
    public const string MeterName = "Rag.Ingestion.CleanStage";

    private readonly IEnterprisePrivacyService _privacy;
    private readonly CleanupOptions _o;
    private readonly ILogger<CleanupManager> _logger;
    private readonly Counter<long> _documents;
    private readonly Counter<long> _findings;
    private readonly Counter<long> _failures;
    private readonly Histogram<double> _durationMs;

    public CleanupManager(
        IEnterprisePrivacyService privacy,
        IOptions<CleanupOptions> options,
        IMeterFactory meterFactory,
        ILogger<CleanupManager> logger)
    {
        _privacy = privacy;
        _o = options.Value;
        _logger = logger;

        var meter = meterFactory.Create(MeterName);
        _documents = meter.CreateCounter<long>("rag_clean_stage_documents_total");
        _findings = meter.CreateCounter<long>("rag_clean_stage_pii_findings_total");
        _failures = meter.CreateCounter<long>("rag_clean_stage_failures_total");
        _durationMs = meter.CreateHistogram<double>("rag_clean_stage_duration_ms", "ms");
    }

    public async Task<CleanupOutcome> CleanFileAsync(ExtractedFilePackage filePackage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePackage);
        cancellationToken.ThrowIfCancellationRequested();

        var started = Stopwatch.GetTimestamp();
        using var span = TraceSource.StartActivity("CleanStage.Execute");
        span?.SetTag("rag.file_id", filePackage.FileId);
        span?.SetTag("rag.version", filePackage.VersionTag);
        // Never the raw tenant id on spans; omitted entirely unless a salt is configured.
        if (_o.TelemetryTenantSalt is { Length: > 0 } salt)
            span?.SetTag("rag.tenant_key", Convert.ToHexString(
                HMACSHA256.HashData(Encoding.UTF8.GetBytes(salt), Encoding.UTF8.GetBytes(filePackage.TenantId)), 0, 8));

        try
        {
            var outcome = await RunAsync(filePackage, cancellationToken);

            span?.SetTag("rag.handling", outcome.Handling.ToString());
            span?.SetTag("rag.chars", outcome.Profile.CharCount);
            _documents.Add(1, new KeyValuePair<string, object?>("handling", outcome.Handling.ToString()));
            foreach (var (category, count) in outcome.PrivacyFindingsByCategory)
                _findings.Add(count, new KeyValuePair<string, object?>("category", category.ToString()));
            _durationMs.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            span?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            _failures.Add(1);
            throw;
        }
    }

    private async Task<CleanupOutcome> RunAsync(ExtractedFilePackage pkg, CancellationToken ct)
    {
        var raw = pkg.ExtractedTextWithMarkers ?? string.Empty;
        var rules = new List<string>();
        var notes = new List<string>();

        // Fail fast: no scanning or hashing work for documents the policy will not accept anyway.
        if (raw.Length > _o.MaxDocumentChars)
        {
            notes.Add("exceeds_max_document_chars");
            return Build(OutcomeHandling.BlockedByPolicy, null, null, ProfileOf(raw.Length, pkg, null, 0d), null, rules, notes);
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

        var sanitized = TextSanitizer.Sanitize(raw, _o.UnicodeForm);
        rules.Add($"unicode-sanitize-{_o.UnicodeForm}");

        if (sanitized.Length > _o.MaxDocumentChars) // NFKC can expand a single character to many
        {
            notes.Add("exceeds_max_document_chars_after_normalization");
            return Build(OutcomeHandling.BlockedByPolicy, null, null, ProfileOf(sanitized.Length, pkg, null, 0d), sha256, rules, notes);
        }

        var quality = TextQualityGate.Evaluate(sanitized, pkg.OcrConfidence, _o);
        notes.AddRange(quality.Notes);
        rules.Add("quality-gate");
        if (quality.ShouldQuarantine)
        {
            return Build(OutcomeHandling.QuarantinedForManualReview, null, null,
                ProfileOf(sanitized.Length, pkg, null, quality.SuspectCharRatio), sha256, rules, notes);
        }

        var byLanguage = new Dictionary<string, int> { ["ar"] = Scripts.ArabicLetters(sanitized), ["en"] = Scripts.LatinLetters(sanitized) }
            .Where(kv => kv.Value > 0).ToDictionary();
        rules.Add("script-profile");
        var profile = ProfileOf(sanitized.Length, pkg, byLanguage, quality.SuspectCharRatio);

        var privacy = await _privacy.ProtectTextAsync(
            pkg.TenantId, pkg.FileId, pkg.VersionTag, sanitized,
            forExternalModelEgress: _o.IndexingLeavesTrustBoundary, ct);
        rules.Add("privacy-shield");
        notes.AddRange(privacy.Warnings);

        var byCategory = privacy.Findings.GroupBy(f => f.Category).ToDictionary(g => g.Key, g => g.Count());

        if (!privacy.Succeeded || privacy.ShouldQuarantine)
        {
            notes.Add(privacy.FailureReason ?? "privacy_quarantine");
            var handling = privacy.Retryable ? OutcomeHandling.DeferredForRetry : OutcomeHandling.QuarantinedForManualReview;
            return Build(handling, null, privacy.VaultCorrelationId, profile, sha256, rules, notes, byCategory);
        }

        _logger.LogInformation(
            "Cleaned {FileId} v{VersionTag} sha256={Hash} chars={Chars} lang={Language} findings={Count}",
            pkg.FileId, pkg.VersionTag, sha256[..12], sanitized.Length, profile.PrimaryLanguage, privacy.Findings.Count);

        return Build(OutcomeHandling.ReadyForIndexing, privacy.ProtectedText, privacy.VaultCorrelationId, profile, sha256, rules, notes, byCategory);
    }

    private CleanupOutcome Build(
        OutcomeHandling handling,
        string? text,
        string? correlationId,
        DocumentProfile profile,
        string? sha256,
        List<string> rules,
        List<string> notes,
        Dictionary<PrivacyCategory, int>? findingsByCategory = null) =>
        new(handling, text, profile, sha256, _o.PipelineVersion, correlationId,
            findingsByCategory ?? [], rules, notes);

    private static DocumentProfile ProfileOf(
        int chars, ExtractedFilePackage pkg, IReadOnlyDictionary<string, int>? byLanguage, double suspectRatio)
    {
        byLanguage ??= new Dictionary<string, int>();
        var primary = byLanguage.Count == 0 ? null : byLanguage.MaxBy(kv => kv.Value).Key;
        return new DocumentProfile(primary, byLanguage, chars, pkg.OcrConfidence, suspectRatio);
    }
}
