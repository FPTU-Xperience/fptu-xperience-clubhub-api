using System.IO.Compression;
using System.Text;

namespace ClubReportHub.Shared.Experience;

public static class EditorialPublicMedia
{
    public const string BinaryContentType = "application/octet-stream";

    public static string Kind(string scope) => $"editorial-public-{scope}";

    public static string? Scope(string kind) => kind switch
    {
        "editorial-public-club" => "club",
        "editorial-public-activity" => "activity",
        "editorial-public-application" => "application",
        _ => null
    };

    public static string Folder(string scope) => scope switch
    {
        "club" => "clubs",
        "activity" => "activities",
        "application" => "activity-applications",
        _ => throw new ArgumentOutOfRangeException(nameof(scope))
    };

    public static string Extension(string contentType) => contentType switch
    {
        "image/jpeg" => "jpg",
        "image/png" => "png",
        "image/webp" => "webp",
        "video/mp4" => "mp4",
        "video/webm" => "webm",
        BinaryContentType => "bin",
        "application/pdf" => "pdf",
        "application/msword" => "doc",
        "application/vnd.ms-excel" => "xls",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "docx",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "xlsx",
        _ => ""
    };

    public static bool IsDocument(string contentType) => Extension(contentType) is "bin" or "pdf" or "doc" or "xls" or "docx" or "xlsx";

    public static long MaximumBytes(string contentType) => contentType switch
    {
        "video/mp4" or "video/webm" => 25L * 1024 * 1024,
        _ when IsDocument(contentType) => 20L * 1024 * 1024,
        _ when Extension(contentType).Length > 0 => 5L * 1024 * 1024,
        _ => 0
    };

    public static void ValidateDocument(byte[] bytes, string contentType)
    {
        if (contentType == BinaryContentType) return;

        var extension = Extension(contentType);
        var data = bytes.AsSpan();
        var signature = extension switch
        {
            "pdf" => data.StartsWith("%PDF-"u8),
            "doc" or "xls" => data.StartsWith(new byte[] { 208, 207, 17, 224, 161, 177, 26, 225 }),
            "docx" or "xlsx" => data.StartsWith(new byte[] { 80, 75, 3, 4 }),
            _ => false
        };
        if (!signature) throw new InvalidDataException("File contents must match the declared type.");
        if (extension is "docx" or "xlsx")
        {
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            if (archive.Entries.Count > 2000 || archive.Entries.Sum(entry => entry.Length) > 100L * 1024 * 1024
                || archive.GetEntry("[Content_Types].xml") is null
                || archive.GetEntry(extension == "docx" ? "word/document.xml" : "xl/workbook.xml") is null
                || archive.Entries.Any(entry => entry.FullName.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)
                    || entry.FullName.Contains("/embeddings/", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Use a valid Office document without macros or embedded files.");
        }
        if (extension == "pdf")
        {
            var text = Encoding.Latin1.GetString(bytes);
            if (new[] { "/JavaScript", "/JS", "/Launch", "/EmbeddedFile" }.Any(text.Contains))
                throw new InvalidDataException("Use a PDF without active scripts or embedded files.");
        }
    }
}
