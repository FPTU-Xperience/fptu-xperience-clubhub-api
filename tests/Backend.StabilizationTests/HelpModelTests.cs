using System.Net;
using System.Text.Json;
using ApiGateway.Help;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Backend.StabilizationTests;

public class HelpModelTests
{
    private static readonly HelpTopic[] PublicTopics =
    [
        new("activity-register", "clubhub", "activities", "Đăng ký hoạt động", "Curated instructions",
            "activities", "Mở Hoạt động", ["đăng ký hoạt động"], Coverage: "Đối tượng, hạn đăng ký, sức chứa"),
    ];

    [Fact]
    public async Task ResponsesAdapterSendsAllowedTopicPurposeWithoutPrivateScope()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, """
            {"output":[{"type":"reasoning"},{"type":"message","content":[{"type":"output_text","text":"{\"kind\":\"topic\",\"topicId\":\"activity-register\"}"}]}]}
            """);
        var model = CreateModel(proxy);

        Assert.Equal(new HelpIntent("topic", "activity-register"), await model.InterpretAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal("https://example.test/gateway/v1/responses", proxy.Address);
        using var json = JsonDocument.Parse(proxy.Body!);
        Assert.False(json.RootElement.GetProperty("store").GetBoolean());
        using var input = JsonDocument.Parse(json.RootElement.GetProperty("input").GetString()!);
        var candidate = input.RootElement.GetProperty("candidates")[0];
        Assert.Equal("activity-register", candidate.GetProperty("id").GetString());
        Assert.Equal("activities", candidate.GetProperty("screen").GetString());
        Assert.Equal("Curated instructions", candidate.GetProperty("purpose").GetString());
        Assert.Equal("Đối tượng, hạn đăng ký, sức chứa", candidate.GetProperty("coverage").GetString());
        Assert.Equal("đăng ký hoạt động", candidate.GetProperty("aliases")[0].GetString());
        Assert.False(input.RootElement.TryGetProperty("clubId", out _));
        Assert.False(input.RootElement.TryGetProperty("history", out _));
    }

    [Fact]
    public async Task ComplexModelCanUseReasoningWithoutSendingTheConversation()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, """
            {"output":[{"type":"message","content":[{"type":"output_text","text":"{\"kind\":\"clarify\",\"detail\":\"Bạn muốn đăng ký hay xem điều kiện tham gia?\"}"}]}]}
            """);
        var model = CreateModel(proxy, complexModel: "configured-model", reasoningEffort: "medium");
        Assert.Equal(new HelpIntent("clarify", Detail: "Bạn muốn đăng ký hay xem điều kiện tham gia?"),
            await model.InterpretAsync("Còn phần kia?", PublicTopics, default, complex: true, previousTopic: "Đăng ký hoạt động"));

        using var json = JsonDocument.Parse(proxy.Body!);
        Assert.Equal("configured-model", json.RootElement.GetProperty("model").GetString());
        Assert.Equal("medium", json.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        using var input = JsonDocument.Parse(json.RootElement.GetProperty("input").GetString()!);
        Assert.Equal("Đăng ký hoạt động", input.RootElement.GetProperty("previousTopic").GetString());
        Assert.False(input.RootElement.TryGetProperty("history", out _));
        Assert.False(input.RootElement.TryGetProperty("semesterId", out _));
    }

    [Fact]
    public async Task RelatedGuidanceCanOnlyReferenceKnownTopicsFromTheSameAudienceWithoutClubPermission()
    {
        const string response = """
            {"kind":"topic","topicId":"activity-register","relatedTopicIds":["activity-register","restricted","other-app","profile","invented","profile","history","extra"]}
            """;
        var proxy = new ProxyStub(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = response } } } }
        }));
        var primary = PublicTopics[0];
        var intent = await CreateModel(proxy).InterpretAsync("Tham gia rồi kết quả xuất hiện ở đâu?",
        [
            primary,
            primary with { Id = "restricted", ClubPermission = "manage" },
            primary with { Id = "other-app", Audience = "admin" },
            primary with { Id = "profile" },
            primary with { Id = "history" },
            primary with { Id = "extra" }
        ], default);

        Assert.Equal("activity-register", intent?.TopicId);
        Assert.Equal(new[] { "profile", "history" }, intent?.RelatedTopicIds);
    }

    [Theory]
    [InlineData(200, """{"output":[{"type":"message","content":[{"type":"output_text","text":"https://example.test"}]}]}""")]
    [InlineData(200, """{"output":[{"type":"message","content":[{"type":"output_text","text":"{\"kind\":\"topic\",\"topicId\":\"admin-accounts\"}"}]}]}""")]
    [InlineData(200, """{"output":[{"type":"message","content":[{"type":"output_text","text":"activity-register"},{"type":"output_text","text":"activity-register"}]}]}""")]
    [InlineData(200, "not json")]
    [InlineData(429, "{}")]
    [InlineData(503, "{}")]
    public async Task InvalidOrUnavailableProviderReturnsFallback(int status, string response)
    {
        var proxy = new ProxyStub((HttpStatusCode)status, response);
        Assert.Null(await CreateModel(proxy).InterpretAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal(1, proxy.Calls);
    }

    [Fact]
    public async Task TimeoutFallsBackWithoutSendingTwice()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, "", delay: TimeSpan.FromSeconds(1));
        var model = CreateModel(proxy, timeout: TimeSpan.FromMilliseconds(150));
        Assert.Null(await model.InterpretAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal(1, proxy.Calls);
    }

    [Fact]
    public async Task NoExternalCallWithoutExplicitOptIn()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, "{}");
        var model = CreateModel(proxy, allowExternal: false);

        Assert.False(model.IsConfigured);
        Assert.Null(await model.InterpretAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal(0, proxy.Calls);
    }

    private static HelpModel CreateModel(ProxyStub proxy, bool allowExternal = true, TimeSpan? timeout = null,
        string? complexModel = null, string? reasoningEffort = null) =>
        new(new HttpClient(proxy) { Timeout = timeout ?? TimeSpan.FromSeconds(5) },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HelpChat:AllowExternal"] = allowExternal.ToString(),
                ["HelpChat:BaseUrl"] = "https://example.test/gateway/v1/",
                ["HelpChat:ApiKey"] = "unit-test-value",
                ["HelpChat:ComplexModel"] = complexModel,
                ["HelpChat:ReasoningEffort"] = reasoningEffort
            }).Build(), NullLogger<HelpModel>.Instance);

    private sealed class ProxyStub(HttpStatusCode status, string response, TimeSpan? delay = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Address { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Address = request.RequestUri?.AbsoluteUri;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (delay.HasValue) await Task.Delay(delay.Value, cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response) };
        }
    }
}
