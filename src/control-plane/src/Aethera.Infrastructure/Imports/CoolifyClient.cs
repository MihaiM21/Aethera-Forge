using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aethera.Infrastructure.Imports;

/// <summary>Where a Coolify installation is and how to read it. The token is used for one request chain and never stored or logged.</summary>
public sealed record CoolifySource(Uri ApiBase, string Token)
{
    /// <summary>Never print the token by accident.</summary>
    public override string ToString() => ApiBase.ToString();
}

/// <summary>Reading Coolify failed. The message is safe to show: it never holds the token or anything Coolify sent.</summary>
public sealed class CoolifyException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Coolify answered 404: an older version without this part of the API, or something that is gone.</summary>
    public bool NotFound { get; init; }
}

/// <summary>Read-only access to Coolify's REST API (<c>/api/v1</c>), for the import.</summary>
public interface ICoolifyApi
{
    /// <summary>GETs a list, e.g. <c>applications</c> or <c>projects/{uuid}/environments</c>.</summary>
    Task<JsonArray> ListAsync(CoolifySource source, string path, CancellationToken cancellationToken);

    /// <summary>GETs an object, e.g. <c>databases/{uuid}/storages</c>.</summary>
    Task<JsonObject> ObjectAsync(CoolifySource source, string path, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class CoolifyClient : ICoolifyApi, IDisposable
{
    private const int MaxResponseBytes = 20 * 1024 * 1024;

    private readonly HttpClient _http;

    public CoolifyClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken)).Where(IsAllowedTarget).ToArray();
                if (addresses.Length == 0) throw new HttpRequestException("The address is not allowed.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        _http = Client(handler);
    }

    /// <summary>For tests: the same client over another transport.</summary>
    public CoolifyClient(HttpMessageHandler transport) => _http = Client(transport);

    private static HttpClient Client(HttpMessageHandler handler) =>
        new(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxResponseBytes };

    /// <summary>
    /// Coolify usually sits on the same private network, so private addresses are allowed (the caller is an administrator). Loopback,
    /// link-local (cloud metadata services), multicast and unspecified addresses are not: nothing to import lives there.
    /// </summary>
    public static bool IsAllowedTarget(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)) return false;
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? !(bytes[0] == 0 || (bytes[0] == 169 && bytes[1] == 254) || bytes[0] >= 224)
            : !(address.IsIPv6LinkLocal || address.IsIPv6Multicast);
    }

    /// <summary>The API root of what an administrator types: the panel's address, with or without <c>/api/v1</c>.</summary>
    public static Uri? ApiBaseOf(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return null;
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Host.Length == 0) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase)) path = path[..^"/api/v1".Length];
        return new Uri($"{uri.Scheme}://{uri.Authority}{path}/api/v1/");
    }

    public async Task<JsonArray> ListAsync(CoolifySource source, string path, CancellationToken cancellationToken) =>
        await GetAsync(source, path, cancellationToken) as JsonArray ?? throw new CoolifyException($"Coolify's answer for '{path}' was not a list.");

    public async Task<JsonObject> ObjectAsync(CoolifySource source, string path, CancellationToken cancellationToken) =>
        await GetAsync(source, path, cancellationToken) as JsonObject ?? throw new CoolifyException($"Coolify's answer for '{path}' was not an object.");

    private async Task<JsonNode?> GetAsync(CoolifySource source, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(source.ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("Aethera-Import/1");
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new CoolifyException("Coolify refused the token. Check it, and that API access is enabled in Coolify.");
            if (!response.IsSuccessStatusCode)
                throw new CoolifyException($"Coolify answered {(int)response.StatusCode} for '{path}'. Is this the address of the Coolify panel?")
                    { NotFound = response.StatusCode == HttpStatusCode.NotFound };
            return JsonNode.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        }
        catch (JsonException ex)
        {
            throw new CoolifyException("The address did not answer with JSON. Is this the address of the Coolify panel?", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or FormatException)
        {
            throw new CoolifyException("Coolify could not be reached at this address.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CoolifyException("Coolify took too long to answer.", ex);
        }
    }

    public void Dispose() => _http.Dispose();
}
