using Aethera.Api.Features.Deployments;

namespace Aethera.Api.Tests.Deployments;

public sealed class WebhookRateLimiterTests
{
    [Fact]
    public void OneSendersWebhookIsBounded_AndOthersAreNotAffected()
    {
        using var limiter = new WebhookRateLimiter();
        for (var i = 0; i < WebhookRateLimiter.PermitsPerMinute; i++) Assert.Null(limiter.TryAcquire("192.0.2.1|/webhooks/git/a"));

        Assert.Equal(429, limiter.TryAcquire("192.0.2.1|/webhooks/git/a")?.Status);
        Assert.Null(limiter.TryAcquire("192.0.2.2|/webhooks/git/a"));
        Assert.Null(limiter.TryAcquire("192.0.2.1|/webhooks/git/b"));
    }
}
