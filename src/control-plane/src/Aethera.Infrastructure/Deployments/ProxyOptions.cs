namespace Aethera.Infrastructure.Deployments;

/// <summary>Reverse proxy settings (<c>Aethera:Proxy</c>).</summary>
public sealed class ProxyOptions
{
    public const string SectionName = "Aethera:Proxy";

    /// <summary>Let's Encrypt contact. Empty disables automatic HTTPS (routes still work over HTTP).</summary>
    public string? AcmeEmail { get; set; }

    /// <summary>Docker network shared by the proxy and routed applications.</summary>
    public string Network { get; set; } = "aethera-proxy";

    /// <summary>Traefik version tag; empty = the agent's default.</summary>
    public string? Version { get; set; }

    /// <summary>Use the Let's Encrypt staging CA (untrusted certificates, no rate limits) while testing.</summary>
    public bool Staging { get; set; }

    /// <summary>
    /// Host ports of the proxy on the control plane's own machine when it is first connected (<c>AETHERA_PROXY_HTTP_PORT</c>, written by the
    /// installer when another proxy holds 80 or 443, ADR 0017). After that the server's own setting counts.
    /// </summary>
    public int HttpPort { get; set; } = 80;

    /// <inheritdoc cref="HttpPort"/>
    public int HttpsPort { get; set; } = 443;

    /// <summary>
    /// The domain of the Aethera UI (<c>AETHERA_DOMAIN</c>): the first value of Settings &gt; System, which wins once saved there (ADR 0011).
    /// Empty = the UI is only served on its own port.
    /// </summary>
    public string? ControlPlaneDomain { get; set; }

    /// <summary>Serve <see cref="ControlPlaneDomain"/> over HTTPS (HTTP redirects to it).</summary>
    public bool ControlPlaneHttps { get; set; } = true;

    /// <summary>Set at start from the master key (<see cref="ProxyTrust"/>); not a setting.</summary>
    public string? TrustToken { get; set; }
}
