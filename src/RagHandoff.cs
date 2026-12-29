using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Rag.Ingestion.Cleaning;

public enum ChunkProfile { Policy, Table, Technical, Faq, Narrative }

/// <summary>
/// Starting hints for the chunking and retrieval systems, which may override them. Not a standard: tune against your own
/// golden questions. The K values depend far more on the collection and the query than on any one document.
/// </summary>
public sealed record RetrievalBudget(
    [property: Range(64, 8192)] int ChunkTokens,
    int OverlapTokens,
    int KRetrieve,
    int KRerank,
    int KContext);

public sealed record IndexingRequest(
    string IdempotencyKey,
    string TenantId,
    string FileId,
    string VersionTag,
    string Text,
    string? Language,
    ChunkProfile Profile,
    RetrievalBudget Budget,
    string BudgetBasis = "")
{
    public override string ToString() => $"IndexingRequest {{ {IdempotencyKey} }}";
}

/// <summary>
/// Hands a cleaned document to chunking (for example Docling's HybridChunker). It only chooses a profile; it does not
/// chunk. Access-control lists and retrieval filters remain the indexer's responsibility.
/// </summary>
public static partial class RagHandoff
{
    public static readonly IReadOnlyDictionary<ChunkProfile, RetrievalBudget> DefaultBudgets =
        new Dictionary<ChunkProfile, RetrievalBudget>
        {
            [ChunkProfile.Policy] = new(512, 64, 100, 25, 8),
            [ChunkProfile.Table] = new(384, 0, 100, 25, 6),
            [ChunkProfile.Technical] = new(640, 80, 100, 25, 6),
            [ChunkProfile.Faq] = new(256, 0, 60, 20, 6),
            [ChunkProfile.Narrative] = new(768, 96, 100, 25, 5)
        };

    public static IndexingRequest Create(
        CleanupOutcome outcome, ExtractedFilePackage package,
        IReadOnlyDictionary<ChunkProfile, RetrievalBudget>? budgets = null)
    {
        if (outcome is not { Handling: OutcomeHandling.ReadyForIndexing, TidiedText: { } text })
            throw new InvalidOperationException($"Only ReadyForIndexing documents may be indexed (was {outcome.Handling}).");

        var profile = Classify(text, package);
        var (budget, basis) = budgets is null
            ? Suggest(profile, text)
            : (budgets[profile], $"configured:{profile}");
        return new IndexingRequest(
            $"{package.TenantId}/{package.FileId}/{package.VersionTag}/{outcome.PipelineVersion}",
            package.TenantId, package.FileId, package.VersionTag, text, outcome.Profile.PrimaryLanguage,
            profile, budget, basis);
    }

    /// <summary>
    /// Fits the chunk size to the document's typical section, within limits per profile, and changes KContext so that the
    /// context passed to the model stays about the same size. Tables, and texts with under three sections, keep the default.
    /// </summary>
    public static (RetrievalBudget Budget, string Basis) Suggest(ChunkProfile profile, string text)
    {
        var budget = DefaultBudgets[profile];
        var sections = SectionBreak().Split(text).Select(s => s.Trim().Length).Where(n => n > 0).Order().ToArray();
        if (profile == ChunkProfile.Table || sections.Length < 3) return (budget, $"default:{profile}");

        var (min, max) = profile switch
        {
            ChunkProfile.Policy => (256, 768),
            ChunkProfile.Faq => (128, 384),
            _ => (384, 1024)
        };
        var median = sections[sections.Length / 2] / 4; // about four characters per token; an estimate, not a tokenizer
        var chunk = Math.Clamp((median + median / 5 + 63) / 64 * 64, min, max);
        return (budget with
        {
            ChunkTokens = chunk,
            OverlapTokens = budget.OverlapTokens * chunk / budget.ChunkTokens,
            KContext = Math.Clamp((int)Math.Round((double)budget.ChunkTokens * budget.KContext / chunk), 3, 10)
        }, $"measured:{profile};sections={sections.Length};medianTokens~{median}");
    }

    /// <summary>An explicit "document_class" note from upstream wins; otherwise the structure decides, not the language.</summary>
    public static ChunkProfile Classify(string text, ExtractedFilePackage package)
    {
        if (package.ExtraNotes?.TryGetValue("document_class", out var declared) == true &&
            Enum.TryParse<ChunkProfile>(declared, ignoreCase: true, out var explicitProfile) &&
            Enum.IsDefined(explicitProfile))
            return explicitProfile;

        if (package.FileFormatLabel.Contains("csv", StringComparison.OrdinalIgnoreCase) ||
            package.FileFormatLabel.Contains("xls", StringComparison.OrdinalIgnoreCase))
            return ChunkProfile.Table;

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return ChunkProfile.Narrative;
        if (lines.Count(l => l.StartsWith('|')) * 2 > lines.Length) return ChunkProfile.Table;
        if (lines.Count(l => l.StartsWith("```", StringComparison.Ordinal)) >= 2) return ChunkProfile.Technical;
        if (lines.Count(l => l.EndsWith('?') || l.EndsWith('؟')) >= 3) return ChunkProfile.Faq;
        return lines.Count(l => ClauseStart().IsMatch(l)) >= 3 ? ChunkProfile.Policy : ChunkProfile.Narrative;
    }

    // A blank line, or the start of a heading, numbered clause or question.
    [GeneratedRegex(@"\n\s*\n|\n(?=#{1,6}\s|\d{1,3}(?:\.\d{1,3})+\.?\s|(?:Article|Clause|Section)\s+\d|(?:المادة|البند)\s|Q[:.])", RegexOptions.IgnoreCase)]
    private static partial Regex SectionBreak();

    [GeneratedRegex(@"^(?:\d{1,3}(?:\.\d{1,3})+\.?\s|(?:Article|Clause|Section)\s+\d|(?:المادة|البند)\s)", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseStart();
}
