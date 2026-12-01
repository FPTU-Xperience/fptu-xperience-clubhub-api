using System.Globalization;
using System.Text;

namespace ClubReportHub.Shared.Experience;

/// <summary>
/// Provides Vietnamese diacritic-insensitive substring matching for search queries.
/// </summary>
public static class VietnameseTextSearch
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="source"/> contains <paramref name="query"/>
    /// ignoring Vietnamese diacritics (including đ/Đ) and letter case.
    /// </summary>
    public static bool ContainsIgnoreDiacritics(string? source, string? query)
    {
        var normalizedQuery = Normalize(query);
        if (normalizedQuery.Length == 0)
        {
            return true;
        }

        if (string.IsNullOrEmpty(source))
        {
            return false;
        }

        return Normalize(source).Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strips diacritics (and maps đ/Đ to d) so strings can be compared accent-insensitively.
    /// </summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => ch
            });
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
