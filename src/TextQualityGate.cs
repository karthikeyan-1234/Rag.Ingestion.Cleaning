using System.Globalization;

namespace Rag.Ingestion.Cleaning;

public sealed record QualityReport(
    double SuspectCharRatio,
    double? OcrConfidence,
    bool ShouldQuarantine,
    IReadOnlyList<string> Notes);

/// <summary>
/// Cheap deterministic extraction-quality checks (the same family as Gopher/FineWeb-style corpus filters).
/// Deeper evaluation belongs in an offline harness (Ragas/DeepEval/promptfoo), not in the ingestion hot path.
/// </summary>
public static class TextQualityGate
{
    public static QualityReport Evaluate(string text, double? ocrConfidence, CleanupOptions options)
    {
        long nonWhitespace = 0, suspect = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            nonWhitespace++;
            // U+FFFD = decode failure; U+E000-F8FF = private-use glyph codes from broken PDF font maps
            if (c == '\uFFFD' || c is >= '\uE000' and <= '\uF8FF') suspect++;
        }

        var ratio = nonWhitespace == 0 ? 0d : (double)suspect / nonWhitespace;
        var notes = new List<string>();
        var quarantine = false;

        if (nonWhitespace == 0)
        {
            notes.Add("empty_after_sanitization");
            quarantine = true;
        }

        if (ratio > options.MaxSuspectCharRatio)
        {
            notes.Add($"garbled_text_ratio:{ratio.ToString("F3", CultureInfo.InvariantCulture)}");
            quarantine = true;
        }

        if (ocrConfidence is { } ocr)
        {
            if (ocr < options.MinOcrConfidence)
            {
                notes.Add($"ocr_confidence_below_minimum:{ocr.ToString("F2", CultureInfo.InvariantCulture)}");
                quarantine = true;
            }
            else if (ocr < options.WarnOcrConfidenceBelow)
            {
                notes.Add($"low_ocr_confidence:{ocr.ToString("F2", CultureInfo.InvariantCulture)}");
            }
        }

        return new QualityReport(ratio, ocrConfidence, quarantine, notes);
    }
}
