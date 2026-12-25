using System.Security.Cryptography;
using Aethera.Infrastructure.Crypto;

namespace Aethera.Infrastructure.Deployments;

/// <summary>
/// How the control plane recognises requests that came through its own proxy. The proxy shares a network with every routed
/// application and has no fixed address, so an address cannot be trusted: instead its route for the UI adds a header with a value
/// only the two know, derived from the master key.
/// </summary>
public static class ProxyTrust
{
    public const string HeaderName = "X-Aethera-Proxy";

    public static string Token(MasterKeyring keyring) =>
        keyring.TryGet(keyring.CurrentVersion, out var key)
            ? Convert.ToHexStringLower(HMACSHA256.HashData(key, "aethera.proxy-trust.v1"u8.ToArray()))
            : throw new InvalidOperationException("The current master key is not loaded.");
}
