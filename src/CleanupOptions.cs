using System.ComponentModel.DataAnnotations;
using System.Text;

namespace Rag.Ingestion.Cleaning;

public sealed class CleanupOptions
{
    /// <summary>Bump whenever cleaning/privacy behaviour changes so affected documents can be re-indexed.</summary>
    public string PipelineVersion { get; init; } = "clean-4.0";

    [Range(1_000, 50_000_000)]
    public int MaxDocumentChars { get; init; } = 2_000_000;

    /// <summary>NFKC folds PDF ligatures (ﬁ, ﬂ) and Arabic presentation forms; use FormC to keep compatibility characters.</summary>
    public NormalizationForm UnicodeForm { get; init; } = NormalizationForm.FormKC;

    /// <summary>Share of U+FFFD / private-use characters above which extraction is considered garbled.</summary>
    [Range(0, 1)]
    public double MaxSuspectCharRatio { get; init; } = 0.02;

    [Range(0, 1)]
    public double MinOcrConfidence { get; init; } = 0.75;

    [Range(0, 1)]
    public double WarnOcrConfidenceBelow { get; init; } = 0.85;

    /// <summary>
    /// True when indexing sends text to a hosted embedding or LLM service. Audit-only categories are then redacted.
    /// Set false only when every consumer of the index runs inside the trust boundary.
    /// </summary>
    public bool IndexingLeavesTrustBoundary { get; init; } = true;

    /// <summary>Secret used to derive a stable, opaque tenant key for trace correlation. Null omits the tag.</summary>
    public string? TelemetryTenantSalt { get; init; }
}

public sealed class PresidioOptions
{
    [Required]
    public Uri AnalyzerBaseUri { get; init; } = new("http://127.0.0.1:3000/");

    /// <summary>Permit http:// to a non-loopback host, only where something else encrypts the hop (service mesh).</summary>
    public bool AllowPlaintext { get; init; }

    [Range(500, 100_000)]
    public int WindowChars { get; init; } = 8_000;

    /// <summary>Must exceed the longest value to be found (a PEM private key is the long case).</summary>
    [Range(0, 5_000)]
    public int WindowOverlapChars { get; init; } = 512;

    /// <summary>Used for a window that has neither Arabic nor Latin letters (numbers only, for instance).</summary>
    [Required]
    public string DefaultLanguage { get; init; } = "en";

    [Range(1, 32)]
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>
    /// A segment containing both scripts is analyzed under both languages, so an English name inside an Arabic
    /// paragraph reaches the English NER model. Set either to null or blank to disable.
    /// </summary>
    public string? ArabicScriptLanguage { get; init; } = "ar";
    public string? LatinScriptLanguage { get; init; } = "en";

    /// <summary>
    /// Before trusting "no findings", confirm the analyzer really supports an entity for every covered category in
    /// every language in use. Cached for <see cref="CoverageCacheSeconds"/>.
    /// </summary>
    public bool VerifyCoverage { get; init; } = true;

    [Range(5, 3600)]
    public int CoverageCacheSeconds { get; init; } = 300;

    /// <summary>
    /// Categories the deployed analyzer can really detect. Keep in step with the Presidio YAML: add
    /// MedicalRecordOrPhi and Address only once a recognizer for them (for example GLiNER) is enabled.
    /// </summary>
    public PrivacyCategory[]? CoveredCategories { get; init; }

    public static readonly IReadOnlyList<PrivacyCategory> ShippedCoverage =
        [PrivacyCategory.Email, PrivacyCategory.Phone, PrivacyCategory.PaymentCard, PrivacyCategory.Iban,
         PrivacyCategory.NationalOrTaxId, PrivacyCategory.PersonName, PrivacyCategory.CustomSecret];

    /// <summary>Null asks Presidio for every entity its registry supports for the language (recommended; control via YAML).</summary>
    public string[]? Entities { get; init; }

    /// <summary>
    /// Presidio entity type to internal category. Unlisted entity types are ignored. LOCATION is deliberately absent:
    /// cities and countries are ubiquitous in policy wording and are not identifying on their own.
    /// </summary>
    public Dictionary<string, PrivacyCategory> EntityMap { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EMAIL_ADDRESS"] = PrivacyCategory.Email,
        ["PHONE_NUMBER"] = PrivacyCategory.Phone,
        ["CREDIT_CARD"] = PrivacyCategory.PaymentCard,
        ["IBAN_CODE"] = PrivacyCategory.Iban,
        ["PERSON"] = PrivacyCategory.PersonName,
        ["AE_EMIRATES_ID"] = PrivacyCategory.NationalOrTaxId,
        ["US_SSN"] = PrivacyCategory.NationalOrTaxId,
        ["MEDICAL_CONDITION"] = PrivacyCategory.MedicalRecordOrPhi,
        ["MEDICATION"] = PrivacyCategory.MedicalRecordOrPhi,
        ["ADDRESS"] = PrivacyCategory.Address,
        ["SECRET"] = PrivacyCategory.CustomSecret
    };
}

public sealed class PrivacyOptions
{
    /// <summary>Any detector or vault failure quarantines the document regardless of tenant policy.</summary>
    public bool ForceFailClosed { get; init; } = true;
}

/// <summary>Raw PII crosses these links, so plain HTTP is refused unless it stays on the host.</summary>
public static class TransportSecurity
{
    public const string Message = "Use https, a loopback address, or set AllowPlaintext when a mesh encrypts the hop.";

    public static bool IsAcceptable(Uri uri, bool allowPlaintext) =>
        uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback || allowPlaintext;
}
