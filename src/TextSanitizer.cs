using System.Globalization;
using System.Text;

namespace Rag.Ingestion.Cleaning;

/// <summary>
/// Deterministic, loss-aware text hygiene: encoding sanity, invisible-character removal, Unicode normalization.
/// Layout concerns (headers, footers, hyphenation, tables) are intentionally NOT handled here; Docling owns those.
/// </summary>
public static class TextSanitizer
{
    public static string Sanitize(string? text, NormalizationForm form)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                var rune = char.ConvertToUtf32(c, text[++i]);
                if (rune is >= 0xE0000 and <= 0xE01EF) continue;    // invisible tags and variation selectors: hidden-text carriers
                if ((rune & 0xFFFE) == 0xFFFE) { sb.Append('\uFFFD'); continue; } // supplementary noncharacters
                sb.Append(c).Append(text[i]);
                continue;
            }

            // Lone surrogates and noncharacters make Normalize() throw, which would poison-pill the ingestion queue.
            if (char.IsSurrogate(c) || c is >= '\uFDD0' and <= '\uFDEF' or >= '\uFFFE') { sb.Append('\uFFFD'); continue; }

            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') continue; // CRLF: the LF is kept
                sb.Append('\n');
                continue;
            }

            if (!IsDroppable(c)) sb.Append(c);
        }

        var cleaned = sb.ToString();
        return cleaned.IsNormalized(form) ? cleaned : cleaned.Normalize(form);
    }

    private static bool IsDroppable(char c) => c switch
    {
        '\t' or '\n' or '\f' => false,                 // \f is a page separator in some extractors
        '\u200C' or '\u200D' => false,                 // ZWNJ/ZWJ are meaningful in Arabic-script and Indic text
        '\u00AD' or '\u200B' or '\u2060' or '\uFEFF' => true,   // soft hyphen, zero-width space, word joiner, BOM
        >= '\u202A' and <= '\u202E' => true,           // bidi embeddings/overrides (Trojan Source, prompt obfuscation)
        >= '\u2066' and <= '\u2069' => true,           // bidi isolates
        _ => char.GetUnicodeCategory(c) == UnicodeCategory.Control
    };
}
