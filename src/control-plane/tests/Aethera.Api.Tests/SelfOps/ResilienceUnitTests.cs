using System.Net;
using System.Text;
using Aethera.Domain;
using Aethera.Infrastructure.Agents;
using Aethera.Infrastructure.SelfOps;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Tests.SelfOps;

public sealed class ResilienceUnitTests
{
    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public void AgentGatewayOptions_AllEndpoints_puts_primary_first_trims_and_deduplicates()
    {
        var options = new AgentGatewayOptions
        {
            PublicEndpoint = " cp1.example.com:9443 ",
            AdditionalEndpoints = ["", "   ", "CP1.example.com:9443", " cp2.example.com:9443 ", "cp2.EXAMPLE.com:9443", "cp3.example.com:9443"],
        };

        Assert.Equal(["cp1.example.com:9443", "cp2.example.com:9443", "cp3.example.com:9443"], options.AllEndpoints);
    }

    [Fact]
    public async Task ReleaseChecker_SetChannel_clears_cache_and_switches_endpoint()
    {
        var stub = new StubHandler(req =>
        {
            var body = req.RequestUri!.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal)
                ? """{"tag_name":"v1.2.0","html_url":"https://example.test/1.2.0","prerelease":false,"draft":false,"assets":[]}"""
                : """[{"tag_name":"v1.3.0-rc.1","html_url":"https://example.test/1.3.0-rc.1","prerelease":true,"draft":false,"assets":[]}]""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });

        var checker = new ReleaseChecker(
            new HttpClient(stub),
            Options.Create(new UpdateOptions { ApiBaseUrl = "https://api.test", Repository = "acme/aethera" }),
            new FakeClock(),
            NullLogger<ReleaseChecker>.Instance)
        { CurrentVersion = "1.0.0" };

        Assert.Equal("stable", checker.Channel);
        var stable = await checker.CheckAsync(default);
        Assert.Equal("1.2.0", stable!.Version);
        Assert.EndsWith("/releases/latest", stub.Requests[^1].AbsolutePath);

        checker.SetChannel("prerelease");
        Assert.Equal("prerelease", checker.Channel);
        Assert.Null(checker.Latest);
        Assert.Null(checker.CheckedAt);
        Assert.Null(checker.LastError);

        var pre = await checker.CheckAsync(default);
        Assert.Equal("1.3.0-rc.1", pre!.Version);
        Assert.Contains("/releases?per_page=", stub.Requests[^1].AbsoluteUri);

        Assert.Throws<ArgumentException>(() => checker.SetChannel("nightly"));
    }

    [Fact]
    public async Task DeadManSwitch_SendPingAsync_handles_success_redirect_ssrf_and_never_echoes_secret_path()
    {
        const string secretUrl = "https://hc-ping.example.com/super-secret-check-uuid-12345";
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        var okClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var okResult = await DeadManSwitchService.SendPingAsync(okClient, secretUrl, allowPrivateTargets: false, now, default);
        Assert.True(okResult.Ok);
        Assert.Equal(200, okResult.StatusCode);
        Assert.Null(okResult.Error);

        var redirectClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)));
        var redirectResult = await DeadManSwitchService.SendPingAsync(redirectClient, secretUrl, allowPrivateTargets: false, now, default);
        Assert.False(redirectResult.Ok);
        Assert.Equal(302, redirectResult.StatusCode);
        Assert.DoesNotContain("super-secret-check-uuid-12345", redirectResult.Error);

        var errorClient = new HttpClient(new StubHandler(_ => throw new HttpRequestException($"Failed request to {secretUrl}")));
        var errorResult = await DeadManSwitchService.SendPingAsync(errorClient, secretUrl, allowPrivateTargets: false, now, default);
        Assert.False(errorResult.Ok);
        Assert.DoesNotContain("super-secret-check-uuid-12345", errorResult.Error);

        var ssrfResult = await DeadManSwitchService.SendPingAsync(okClient, "http://127.0.0.1:8080/ping", allowPrivateTargets: false, now, default);
        Assert.False(ssrfResult.Ok);
        Assert.Null(ssrfResult.StatusCode);
    }
}
