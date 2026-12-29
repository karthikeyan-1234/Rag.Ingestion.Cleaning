using Rag.Ingestion.Cleaning;

namespace Rag.Ingestion.Worker;

/// <summary>Input. Carries raw text, so the queue is encrypted (Rebus encryption).</summary>
public sealed record CleanDocument(ExtractedFilePackage Package);

/// <summary>Output for the chunker/indexer. Delivery is at-least-once: upsert by <c>Request.IdempotencyKey</c>.</summary>
public sealed record DocumentCleaned(IndexingRequest Request);

/// <summary>
/// For human review. Identifiers and reasons only: no text, file name or layout, because none of those have been
/// shown to be clean. Reviewers open the original in the source system.
/// </summary>
public sealed record DocumentHeld(
    string TenantId,
    string FileId,
    string VersionTag,
    OutcomeHandling Handling,
    string? ContentSha256,
    IReadOnlyList<string> Notes);
