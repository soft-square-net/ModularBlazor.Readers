using System.Globalization;
using System.Text;

namespace soft.square.net.Readers.Search;

/// <summary>
/// The same folding as Keywords' <c>TextKey</c>, so a query matches a concept label the way Keywords matches it: lower
/// case, no accents or Arabic diacritics (harakat, shadda, sukun, superscript alef, hamza marks) or tatweel, every alef
/// form as ا, ى as ي, Arabic-Indic and Persian digits as 0-9, punctuation and spaces as single spaces. Ta marbuta and ha
/// stay apart. The index's <c>folded</c> analyzer does the same to the text (<see cref="SearchIndex"/>).
/// </summary>
public static class TextFold
{
    public static string For(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var key = new StringBuilder(decomposed.Length);
        var space = false;
        foreach (var raw in decomposed)
        {
            var c = raw;
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) continue;
            if (c == 'ـ') continue;
            c = c switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                >= '٠' and <= '٩' => (char)('0' + (c - '٠')),
                >= '۰' and <= '۹' => (char)('0' + (c - '۰')),
                _ => c
            };
            if (char.IsLetterOrDigit(c))
            {
                if (space && key.Length > 0) key.Append(' ');
                space = false;
                key.Append(char.ToLowerInvariant(c));
            }
            else space = true;
        }
        return key.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>The folded words of a text.</summary>
    public static string[] Words(string? text) => For(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
