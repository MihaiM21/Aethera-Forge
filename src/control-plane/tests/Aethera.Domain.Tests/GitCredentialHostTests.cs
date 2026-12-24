namespace Aethera.Domain.Tests;

public sealed class GitCredentialHostTests
{
    [Theory]
    [InlineData("github.com", "github.com")]
    [InlineData("  GitHub.com/ ", "github.com")]
    [InlineData("https://git.example.com:443", "git.example.com")]
    [InlineData("git.example.com:8443", "git.example.com:8443")]
    [InlineData("http://git.lan:3000/", "http://git.lan:3000")]
    [InlineData("[2001:db8::1]:8443", "[2001:db8::1]:8443")]
    public void Normalize_AcceptsAHost(string input, string expected) => Assert.Equal(expected, GitCredentialHost.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://github.com/acme/site")]
    [InlineData("user@github.com")]
    [InlineData("github.com evil.example")]
    [InlineData("github.com\\@evil.example")]
    [InlineData("github.com:0")]
    [InlineData("ssh://github.com")]
    public void Normalize_RefusesAnythingElse(string? input) => Assert.Null(GitCredentialHost.Normalize(input));

    [Theory]
    [InlineData("github.com", "https://github.com/acme/site.git")]
    [InlineData("github.com", "https://GitHub.com:443/acme/site")]
    [InlineData("github.com", "https://x-access-token@github.com/acme/site")]
    [InlineData("github.com", "git@github.com:acme/site.git")]
    [InlineData("github.com", "ssh://git@github.com:22/acme/site.git")]
    [InlineData("git.example.com:8443", "https://git.example.com:8443/a/b")]
    [InlineData("http://git.lan:3000", "http://git.lan:3000/a/b")]
    public void Refusal_AllowsTheCredentialsOwnServer(string host, string url) =>
        Assert.Null(GitCredentialHost.Refusal(host, GitCredentialKind.Token, url));

    [Theory]
    [InlineData("github.com", "https://evil.example/acme/site.git")]
    [InlineData("github.com", "https://github.com.evil.example/a/b")]
    [InlineData("github.com", "https://github.com@evil.example/a/b")]
    [InlineData("github.com", "https://github.com\\@evil.example/a/b")]
    [InlineData("github.com", "https://evil.example\\@github.com/a/b")]
    [InlineData("github.com", "https://a@b@github.com/a/b")]
    [InlineData("github.com", "https://github%2ecom/a/b")]
    [InlineData("github.com", "https://github.com:8443/a/b")]
    [InlineData("github.com", "git@evil.example:acme/site.git")]
    [InlineData("github.com", "https://user:password@github.com/a/b")]
    [InlineData("github.com", "http://github.com/a/b")]
    [InlineData("github.com", null)]
    [InlineData(null, "https://github.com/a/b")]
    public void Refusal_RefusesEverythingElse(string? host, string? url) =>
        Assert.NotNull(GitCredentialHost.Refusal(host, GitCredentialKind.Token, url));
}
