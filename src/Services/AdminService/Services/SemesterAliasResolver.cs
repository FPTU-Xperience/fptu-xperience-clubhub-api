using System.Globalization;
using AdminService.Data;

namespace AdminService.Services;

/// <summary>
/// Resolves academic year and term alias pairs from explicit configuration first,
/// falling back to canonical FPTU semester codes such as FALL2026, SPRING2026, SUMMER2026, or FA26.
/// </summary>
public static class SemesterAliasResolver
{
    public static bool TryResolve(
        Semester semester,
        IConfiguration configuration,
        out int year,
        out string term)
    {
        var yearRaw = configuration[$"Workspace:SemesterAliases:{semester.Id:D}:Year"];
        var termRaw = configuration[$"Workspace:SemesterAliases:{semester.Id:D}:Term"];

        if (!string.IsNullOrWhiteSpace(yearRaw) || !string.IsNullOrWhiteSpace(termRaw))
        {
            if (int.TryParse(yearRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out year)
                && !string.IsNullOrWhiteSpace(termRaw))
            {
                term = termRaw.Trim().ToUpperInvariant();
                return true;
            }

            year = 0;
            term = string.Empty;
            return false;
        }

        return TryParseCanonicalCode(semester.SemesterCode, out year, out term);
    }

    public static bool TryParseCanonicalCode(string? semesterCode, out int year, out string term)
    {
        year = 0;
        term = string.Empty;

        if (string.IsNullOrWhiteSpace(semesterCode))
        {
            return false;
        }

        var normalized = semesterCode.Trim().ToUpperInvariant();
        string suffix;

        if (normalized.StartsWith("SPRING", StringComparison.Ordinal))
        {
            term = "SP";
            suffix = normalized["SPRING".Length..];
        }
        else if (normalized.StartsWith("SUMMER", StringComparison.Ordinal))
        {
            term = "SU";
            suffix = normalized["SUMMER".Length..];
        }
        else if (normalized.StartsWith("FALL", StringComparison.Ordinal))
        {
            term = "FA";
            suffix = normalized["FALL".Length..];
        }
        else if (normalized.StartsWith("SP", StringComparison.Ordinal))
        {
            term = "SP";
            suffix = normalized["SP".Length..];
        }
        else if (normalized.StartsWith("SU", StringComparison.Ordinal))
        {
            term = "SU";
            suffix = normalized["SU".Length..];
        }
        else if (normalized.StartsWith("FA", StringComparison.Ordinal))
        {
            term = "FA";
            suffix = normalized["FA".Length..];
        }
        else
        {
            return false;
        }

        if (suffix.Length == 4
            && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out year)
            && year is >= 2000 and <= 2099)
        {
            return true;
        }

        if (suffix.Length == 2
            && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var shortYear))
        {
            year = 2000 + shortYear;
            return true;
        }

        year = 0;
        term = string.Empty;
        return false;
    }
}
