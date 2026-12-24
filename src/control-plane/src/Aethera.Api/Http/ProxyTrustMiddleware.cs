using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aethera.Infrastructure.Deployments;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Http;

/// <summary>
/// Believes <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> of a request that carries the secret of Aethera's own proxy
/// (<see cref="ProxyTrust"/>), so the UI behind its domain sees the real client and https without configuring proxy addresses.
/// Runs before the address based <see cref="ForwardedHeadersSetup"/>; the secret never reaches anything after it.
/// </summary>
public sealed class ProxyTrustMiddleware(RequestDelegate next)
{
    private const string ForwardedFor = "X-Forwarded-For";
    private const string ForwardedProto = "X-Forwarded-Proto";

    public Task InvokeAsync(HttpContext context, IOptions<ProxyOptions> options)
    {
        var headers = context.Request.Headers;
        if (!headers.TryGetValue(ProxyTrust.HeaderName, out var presented)) return next(context);
        headers.Remove(ProxyTrust.HeaderName);

        if (options.Value.TrustToken is { Length: > 0 } expected
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented.ToString()), Encoding.UTF8.GetBytes(expected)))
        {
            // The proxy overwrites both for clients it does not trust itself, so the last value is what it saw.
            if (IPAddress.TryParse(Last(headers[ForwardedFor]), out var client)) context.Connection.RemoteIpAddress = client;
            var scheme = Last(headers[ForwardedProto]).ToLowerInvariant();
            if (scheme is "http" or "https") context.Request.Scheme = scheme;
            headers.Remove(ForwardedFor);
            headers.Remove(ForwardedProto);
        }

        return next(context);
    }

    private static string Last(string? value) => (value ?? "").Split(',')[^1].Trim();
}
