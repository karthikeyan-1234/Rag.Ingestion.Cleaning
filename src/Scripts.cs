using System.Text.RegularExpressions;

namespace Rag.Ingestion.Cleaning;

/// <summary>Arabic or Latin is all that routing needs, so Unicode block classes replace a language-identification model.</summary>
public static partial class Scripts
{
    public static int ArabicLetters(string text) => Arabic().Count(text);

    public static int LatinLetters(string text) => Latin().Count(text);

    [GeneratedRegex(@"[\p{IsArabic}\u0750-\u077F\p{IsArabicPresentationForms-A}\p{IsArabicPresentationForms-B}-[^\p{L}]]")]
    private static partial Regex Arabic();

    [GeneratedRegex(@"[\p{IsBasicLatin}\p{IsLatin-1Supplement}\p{IsLatinExtended-A}-[^\p{L}]]")]
    private static partial Regex Latin();
}
