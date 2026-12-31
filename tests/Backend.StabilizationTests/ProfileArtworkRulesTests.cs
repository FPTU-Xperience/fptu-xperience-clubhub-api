using System.Text.Json;
using AuthService.Endpoints;

namespace Backend.StabilizationTests;

public sealed class ProfileArtworkRulesTests
{
    private const string Valid = """{"schemaVersion":1,"cover":{"publishedUrl":"https://media.test/cover.png","editor":{"client":"web","state":{"title":"Arez.","visible":true}}}}""";
    [Fact]
    public void MalformedStoredMetadataDoesNotBreakCanonicalImageReads()
    {
        Assert.Null(ProfileArtworkRules.ReadStored("invalid"));
        Assert.Null(ProfileArtworkRules.ReadStored("{\"schemaVersion\":2}"));
    }
    [Fact]
    public void PrivateEditorStateRoundTripsAndLegacyImageChangePrunesOnlyItsEntry()
    {
        using var parsed = JsonDocument.Parse(Valid);
        var doc = ProfileArtworkRules.Normalize(parsed.RootElement)!;
        Assert.Equal("Arez.", doc["cover"]!["editor"]!["state"]!["title"]!.GetValue<string>());
        ProfileArtworkRules.PruneUnboundEntries(doc, null, "https://media.test/cover.png");
        Assert.NotNull(doc["cover"]);
        ProfileArtworkRules.PruneUnboundEntries(doc, null, null);
        Assert.Null(doc["cover"]);
    }
    [Theory]
    [InlineData("{\"schemaVersion\":1,\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":2}")]
    [InlineData("{\"schemaVersion\":1,\"extra\":true}")]
    [InlineData("{\"schemaVersion\":1,\"cover\":{\"publishedUrl\":\"http://media.test/a\",\"editor\":{\"client\":\"web\",\"state\":{}}}}")]
    [InlineData("{\"schemaVersion\":1,\"cover\":{\"publishedUrl\":\"https://media.test/a\",\"editor\":{\"client\":\"web\",\"state\":{\"__proto__\":{}}}}}")]
    public void RejectsInvalidOrAmbiguousDocuments(string value)
    {
        using var doc = JsonDocument.Parse(value);
        Assert.ThrowsAny<Exception>(() => ProfileArtworkRules.Normalize(doc.RootElement));
    }
}
