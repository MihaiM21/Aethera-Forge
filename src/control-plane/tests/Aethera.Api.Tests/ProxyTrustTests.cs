using Aethera.Engine.Proxy;

namespace Aethera.Api.Tests;

public sealed class ProxyTrustTests
{
    [Fact]
    public void TheControlPlaneRoute_AddsTheTrustHeaderToWhatItForwards_AndOnlyThen()
    {
        var plain = TraefikProxyProvider.ControlPlaneConfig(new ControlPlaneRoute("ui.example.com", true), acme: true);
        Assert.DoesNotContain("X-Aethera-Proxy", plain);

        var https = TraefikProxyProvider.ControlPlaneConfig(new ControlPlaneRoute("ui.example.com", true) { TrustToken = "abc123" }, acme: true);
        Assert.Contains("    aethera-https:\n      rule: \"Host(`ui.example.com`)\"\n      entryPoints: [websecure]\n      service: aethera\n      middlewares: [aethera-trust]\n", https);
        Assert.Contains("          X-Aethera-Proxy: \"abc123\"\n", https);
        Assert.Contains("    aethera-redirect:\n", https);

        var http = TraefikProxyProvider.ControlPlaneConfig(new ControlPlaneRoute("ui.example.com", false) { TrustToken = "abc123" }, acme: false);
        Assert.Contains("      service: aethera\n      middlewares: [aethera-trust]\n", http);
        Assert.DoesNotContain("aethera-redirect", http);

        Assert.Throws<ArgumentException>(() => TraefikProxyProvider.ControlPlaneConfig(new ControlPlaneRoute("ui.example.com", true) { TrustToken = "a\"b" }, acme: true));
    }
}
