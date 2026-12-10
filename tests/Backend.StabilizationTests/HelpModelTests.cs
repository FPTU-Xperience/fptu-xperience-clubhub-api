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
            "activities", "Mở Hoạt động", ["đăng ký hoạt động"]),
    ];

    [Fact]
    public async Task ResponsesAdapterSendsOnlyQuestionAndAllowedTopicLabels()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, """
            {"output":[{"type":"reasoning"},{"type":"message","content":[{"type":"output_text","text":"activity-register"}]}]}
            """);
        var model = CreateModel(proxy);

        Assert.Equal("activity-register", await model.ChooseAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal("https://example.test/gateway/v1/responses", proxy.Address);
        using var json = JsonDocument.Parse(proxy.Body!);
        Assert.False(json.RootElement.GetProperty("store").GetBoolean());
        using var input = JsonDocument.Parse(json.RootElement.GetProperty("input").GetString()!);
        var candidate = input.RootElement.GetProperty("candidates")[0];
        Assert.Equal("activity-register", candidate.GetProperty("id").GetString());
        Assert.Equal(2, candidate.EnumerateObject().Count());
        Assert.False(input.RootElement.TryGetProperty("clubId", out _));
        Assert.False(input.RootElement.TryGetProperty("history", out _));
    }

    [Theory]
    [InlineData(200, """{"output":[{"type":"message","content":[{"type":"output_text","text":"https://example.test"}]}]}""")]
    [InlineData(200, """{"output":[{"type":"message","content":[{"type":"output_text","text":"admin-accounts"}]}]}""")]
    [InlineData(200, """{"output":[{"type":"message","content":[{"type":"output_text","text":"activity-register"},{"type":"output_text","text":"activity-register"}]}]}""")]
    [InlineData(200, "not json")]
    [InlineData(429, "{}")]
    [InlineData(503, "{}")]
    public async Task InvalidOrUnavailableProviderReturnsFallback(int status, string response)
    {
        var proxy = new ProxyStub((HttpStatusCode)status, response);
        Assert.Null(await CreateModel(proxy).ChooseAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal(1, proxy.Calls);
    }

    [Fact]
    public async Task TimeoutFallsBackWithoutSendingTwice()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, "", delay: TimeSpan.FromSeconds(1));
        var model = CreateModel(proxy, timeout: TimeSpan.FromMilliseconds(150));
        Assert.Null(await model.ChooseAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal(1, proxy.Calls);
    }

    [Fact]
    public async Task NoExternalCallWithoutExplicitOptIn()
    {
        var proxy = new ProxyStub(HttpStatusCode.OK, "{}");
        var model = CreateModel(proxy, allowExternal: false);

        Assert.False(model.IsConfigured);
        Assert.Null(await model.ChooseAsync("Tham gia thế nào?", PublicTopics, default));
        Assert.Equal(0, proxy.Calls);
    }

    private static HelpModel CreateModel(ProxyStub proxy, bool allowExternal = true, TimeSpan? timeout = null) =>
        new(new HttpClient(proxy) { Timeout = timeout ?? TimeSpan.FromSeconds(5) },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HelpChat:AllowExternal"] = allowExternal.ToString(),
                ["HelpChat:BaseUrl"] = "https://example.test/gateway/v1/",
                ["HelpChat:ApiKey"] = "unit-test-value"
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
