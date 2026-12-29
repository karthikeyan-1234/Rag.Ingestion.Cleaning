using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Rag.Ingestion.Cleaning;

public enum ChunkProfile { Policy, Table, Technical, Faq, Narrative }

/// <summary>Starting values only. Tune each profile against Recall@k on your own golden questions.</summary>
public sealed record RetrievalBudget(
    [property: Range(64, 8192)] int ChunkTokens,
    int OverlapTokens,
    int KRetrieve,
    int KContext);

public sealed record IndexingRequest(
    string IdempotencyKey,
    string TenantId,
    string FileId,
    string VersionTag,
    string Text,
    string? Language,
    ChunkProfile Profile,
    RetrievalBudget Budget)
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
            [ChunkProfile.Policy] = new(512, 64, 40, 8),
            [ChunkProfile.Table] = new(384, 0, 40, 6),
            [ChunkProfile.Technical] = new(640, 80, 30, 6),
            [ChunkProfile.Faq] = new(256, 0, 30, 6),
            [ChunkProfile.Narrative] = new(768, 96, 30, 5)
        };

    public static IndexingRequest Create(
        CleanupOutcome outcome, ExtractedFilePackage package,
        IReadOnlyDictionary<ChunkProfile, RetrievalBudget>? budgets = null)
    {
        if (outcome is not { Handling: OutcomeHandling.ReadyForIndexing, TidiedText: { } text })
            throw new InvalidOperationException($"Only ReadyForIndexing documents may be indexed (was {outcome.Handling}).");

        var profile = Classify(text, package);
        return new IndexingRequest(
            $"{package.TenantId}/{package.FileId}/{package.VersionTag}/{outcome.PipelineVersion}",
            package.TenantId, package.FileId, package.VersionTag, text, outcome.Profile.PrimaryLanguage,
            profile, (budgets ?? DefaultBudgets)[profile]);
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

    [GeneratedRegex(@"^(?:\d{1,3}(?:\.\d{1,3})+\.?\s|(?:Article|Clause|Section)\s+\d|(?:المادة|البند)\s)", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseStart();
}
