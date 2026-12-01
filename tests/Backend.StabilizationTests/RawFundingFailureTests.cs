using System.Net;
using System.Reflection;
using System.Text;
using ActivityService.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Backend.StabilizationTests;

public sealed class RawFundingFailureTests
{
    [Theory]
    [InlineData("{\"error\":{\"code\":\"RAW_FUNDING_NOT_GRANTED\"}}", "RAW_FUNDING_NOT_GRANTED", "no raw-point grant")]
    [InlineData("{\"code\":\"RAW_BUDGET_EXCEEDED\"}", "RAW_BUDGET_EXCEEDED", "available raw-point grant")]
    [InlineData("{\"error\":{\"code\":\"RAW_POLICY_REQUIRED\"}}", "RAW_POLICY_REQUIRED", "approved period policy")]
    [InlineData("{\"error\":{\"code\":\"INTERNAL\",\"message\":\"private upstream details\"}}", "RAW_RESERVATION_DENIED", "could not be verified")]
    [InlineData("upstream is unavailable", "RAW_RESERVATION_DENIED", "could not be verified")]
    public async Task ReservationPreservesActionableFailureWithoutForwardingPrivateUpstreamErrors(string body, string code, string expected)
    {
        using var client = new HttpClient(new FailureHandler(body)) { BaseAddress = new Uri("http://authority/") };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Security:InternalWorkflowToken"] = "test-only" }).Build();
        var type = typeof(ActivityApplicationEndpoints).Assembly.GetType("ActivityService.Services.RawFundingClient")!;
        var service = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [client, configuration], null)!;
        var http = new DefaultHttpContext(); http.Request.Headers.Authorization = "Bearer test-only";
        var task = (Task)type.GetMethod("Reserve", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, ["APPLICATION:1", "v1", http, CancellationToken.None])!;
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => task);
        Assert.Equal(code, exception.GetType().GetProperty("Code", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(exception));
        Assert.Contains(expected, exception.Message);
        Assert.DoesNotContain("private upstream details", exception.Message);
    }

    private sealed class FailureHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.True(request.Headers.GetValues("Idempotency-Key").Single().Length <= 100);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
