using System.Threading.RateLimiting;
using Aethera.Api.Http.Errors;

namespace Aethera.Api.Features.Deployments;

/// <summary>
/// Bounds how often one sender may call one webhook: each call costs a database read and a signature check, and an accepted one queues a
/// deployment. A provider sends a handful of events per push, far below this.
/// </summary>
public sealed class WebhookRateLimiter : IDisposable
{
    public const int PermitsPerMinute = 120;

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = PermitsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true,
        }));

    /// <summary>Takes one permit; returns null when allowed, otherwise the 429 problem.</summary>
    public ApiProblem? TryAcquire(string key)
    {
        using var lease = _limiter.AttemptAcquire(key);
        if (lease.IsAcquired) return null;
        var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var value) ? (int)Math.Ceiling(value.TotalSeconds) : 60;
        return ApiProblems.RateLimited(Math.Max(1, retryAfter));
    }

    public void Dispose() => _limiter.Dispose();
}

internal sealed class WebhookRateLimitFilter(WebhookRateLimiter limiter) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        limiter.TryAcquire($"{context.HttpContext.Connection.RemoteIpAddress}|{context.HttpContext.Request.Path}") is { } rejected
            ? ValueTask.FromResult<object?>(rejected)
            : next(context);
}
