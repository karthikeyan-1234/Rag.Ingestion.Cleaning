using System.Globalization;
using System.Text;

namespace Rag.Ingestion.Cleaning;

/// <summary>
/// A detector-only copy of a slice in which evasions are undone: non-ASCII decimal digits (for example Arabic-Indic)
/// become ASCII, line breaks become spaces (identifiers wrap in PDFs), and invisible format characters, tatweel and
/// Arabic vowel marks are removed. Stored text is never
/// changed; spans found on the view are mapped back to the source.
/// </summary>
public sealed class DetectionView
{
    private readonly string _source;
    private readonly int[] _map; // view index -> source index

    private DetectionView(string source, string text, int[] map) => (_source, Text, _map) = (source, text, map);

    public string Text { get; }

    public static DetectionView Create(string source)
    {
        var sb = new StringBuilder(source.Length);
        var map = new List<int>(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (IsIgnorable(c)) continue;
            // Marks after Latin or Arabic letters and digits are stripped; Indic and other scripts keep theirs.
            if (IsMark(c) && sb.Length > 0 && sb[^1] < '\u0900') continue;
            if (c is '\r' or '\n') c = ' ';
            else if (c > 127)
            {
                var category = char.GetUnicodeCategory(c);
                if (category == UnicodeCategory.DecimalDigitNumber) c = (char)('0' + (int)char.GetNumericValue(c));
                else if (category == UnicodeCategory.DashPunctuation || c == '\u2212') c = '-';
                else if (category == UnicodeCategory.SpaceSeparator) c = ' ';
            }
            sb.Append(c);
            map.Add(i);
        }

        return new DetectionView(source, sb.ToString(), [.. map]);
    }

    /// <summary>Maps a UTF-16 span of <see cref="Text"/> to a source span, widened over trailing marks and joiners.</summary>
    public (int Start, int Length) ToSource(int start, int length)
    {
        if (start < 0 || length <= 0 || start + length > _map.Length) throw new ArgumentOutOfRangeException(nameof(start));
        var from = _map[start];
        var to = _map[start + length - 1] + 1;
        while (to < _source.Length && (IsIgnorable(_source[to]) || IsMark(_source[to])))
            to++;
        return (from, to - from);
    }

    private static bool IsMark(char c) =>
        char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;

    private static bool IsIgnorable(char c) =>
        c is '\u0640' or (>= '\u064B' and <= '\u065F') or '\u0670' || char.GetUnicodeCategory(c) == UnicodeCategory.Format;
}
