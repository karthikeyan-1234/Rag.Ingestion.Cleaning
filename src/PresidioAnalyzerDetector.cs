using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rag.Ingestion.Cleaning;

/// <summary>
/// Thin client for the Presidio Analyzer REST container. All recognizers, NLP engines, context words and
/// custom entities (Emirates ID, GLiNER/HF NER) live in Presidio's YAML configuration, not here.
/// Retries/timeouts/circuit breaking come from the HttpClient resilience handler registered in DI.
/// </summary>
public sealed class PresidioAnalyzerDetector(
    HttpClient httpClient,
    IOptions<PresidioOptions> options,
    ILogger<PresidioAnalyzerDetector> logger,
    PresidioCoverage? coverage = null) : IPrivacyDetector
{
    private readonly PresidioOptions _o = options.Value;
    private readonly PresidioCoverage _coverage = coverage ?? new PresidioCoverage(options);

    public string DetectorName => "presidio-analyzer";

    public IReadOnlyCollection<PrivacyCategory> CoveredCategories => _o.CoveredCategories ?? [.. PresidioOptions.ShippedCoverage];

    public async Task<IReadOnlyList<PrivacyFinding>> DetectAsync(
        string text,
        PrivacyPolicy policy,
        CancellationToken cancellationToken)
    {
        var findings = new ConcurrentBag<PrivacyFinding>();

        await Parallel.ForEachAsync(
            Windows(text),
            new ParallelOptions { MaxDegreeOfParallelism = _o.MaxConcurrency, CancellationToken = cancellationToken },
            async (window, ct) =>
            {
                var (from, to) = window;
                var view = DetectionView.Create(text[from..to]);
                var slice = view.Text;
                if (string.IsNullOrWhiteSpace(slice)) return;

                var map = Utf16Offsets.Build(slice);
                foreach (var language in LanguagesFor(slice))
                {
                    await _coverage.EnsureAsync(httpClient, language, ct);
                    var request = new AnalyzeRequest(slice, language, _o.Entities, policy.MinimumConfidence);
                    using var response = await httpClient.PostAsJsonAsync("analyze", request, ct);
                    response.EnsureSuccessStatusCode();

                    // A null body is a broken analyzer, not a clean document.
                    var items = await response.Content.ReadFromJsonAsync<List<AnalyzeResult>>(ct)
                                ?? throw new InvalidDataException("Presidio returned a null result list.");

                    foreach (var item in items)
                    {
                        if (!_o.EntityMap.TryGetValue(item.EntityType, out var category)) continue;

                        var s = Utf16Offsets.ToUtf16(map, item.Start);
                        var e = Utf16Offsets.ToUtf16(map, item.End);
                        if (s < 0 || e <= s || e > slice.Length)
                            throw new InvalidDataException("Presidio returned a span outside the analyzed text.");

                        var (start, length) = view.ToSource(s, e - s);
                        findings.Add(new PrivacyFinding(
                            category, from + start, length, item.Score, DetectorName, $"PRESIDIO-{item.EntityType}"));
                    }
                }
            });

        logger.LogDebug("Presidio returned {Count} mapped findings for tenant {TenantId}",
            findings.Count, policy.TenantId);

        return [.. findings.OrderBy(f => f.StartIndex)];
    }

    /// <summary>Fixed-size windows, cut at whitespace where possible and padded so a value on a boundary is seen whole.</summary>
    private IEnumerable<(int From, int To)> Windows(string text)
    {
        for (var start = 0; start < text.Length;)
        {
            var end = Math.Min(text.Length, start + _o.WindowChars);
            if (end < text.Length)
            {
                var space = text.LastIndexOfAny([' ', '\n', '\t'], end - 1, (end - start) / 2);
                if (space > start) end = space + 1;
            }

            var from = Math.Max(0, start - _o.WindowOverlapChars);
            var to = Math.Min(text.Length, end + _o.WindowOverlapChars);
            if (from > 0 && char.IsLowSurrogate(text[from])) from--;
            if (to < text.Length && char.IsLowSurrogate(text[to])) to++;
            yield return (from, to);
            start = end;
        }
    }

    /// <summary>Every script present gets its own pass, so an English name inside Arabic reaches the English model.</summary>
    private IEnumerable<string> LanguagesFor(string slice)
    {
        const int minLetters = 3;
        var languages = new List<string>(2);
        if (Scripts.ArabicLetters(slice) >= minLetters && !string.IsNullOrWhiteSpace(_o.ArabicScriptLanguage))
            languages.Add(_o.ArabicScriptLanguage);
        if (Scripts.LatinLetters(slice) >= minLetters && !string.IsNullOrWhiteSpace(_o.LatinScriptLanguage))
            languages.Add(_o.LatinScriptLanguage);
        if (languages.Count == 0) languages.Add(_o.DefaultLanguage);
        return languages.Distinct();
    }

    private sealed record AnalyzeRequest(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("language")] string Language,
        [property: JsonPropertyName("entities"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Entities,
        [property: JsonPropertyName("score_threshold")] double ScoreThreshold);

    private sealed record AnalyzeResult(
        [property: JsonPropertyName("entity_type")] string EntityType,
        [property: JsonPropertyName("start")] int Start,
        [property: JsonPropertyName("end")] int End,
        [property: JsonPropertyName("score")] double Score);
}

/// <summary>Presidio is Python and reports offsets in Unicode code points; .NET strings index UTF-16 code units.</summary>
public static class Utf16Offsets
{
    /// <summary>Returns null when the text has no surrogate pairs (offsets are then identical).</summary>
    public static int[]? Build(string text)
    {
        if (!text.Any(char.IsSurrogate)) return null;

        var map = new List<int>(text.Length + 1);
        for (var i = 0; i < text.Length; i++)
        {
            map.Add(i);
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
        }

        map.Add(text.Length);
        return [.. map];
    }

    public static int ToUtf16(int[]? map, int codePointIndex) =>
        map is null ? codePointIndex : codePointIndex >= 0 && codePointIndex < map.Length ? map[codePointIndex] : -1;
}
