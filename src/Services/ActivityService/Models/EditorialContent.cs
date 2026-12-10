using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ActivityService.Models;

[Table("EditorialContent")]
public sealed class EditorialContent
{
    [Key, MaxLength(32)] public string Id { get; set; } = "";
    [MaxLength(30000)] public string Body { get; set; } = "";
    [ConcurrencyCheck] public Guid Version { get; set; }
}

[Table("EditorialFiles")]
public sealed class EditorialFile
{
    public Guid Id { get; set; }
    [MaxLength(32)] public string ContentId { get; set; } = "";
    [MaxLength(200)] public string Name { get; set; } = "";
    [MaxLength(100)] public string MimeType { get; set; } = "";
    [MaxLength(8)] public string Kind { get; set; } = "";
    public long SizeBytes { get; set; }
    [MaxLength(260)] public string StorageKey { get; set; } = "";
    public EditorialContent Content { get; set; } = null!;
}
