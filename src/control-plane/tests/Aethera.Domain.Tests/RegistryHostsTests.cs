namespace Aethera.Domain.Tests;

public sealed class RegistryHostsTests
{
    [Theory]
    [InlineData("nginx", "docker.io")]
    [InlineData("library/nginx:1.27", "docker.io")]
    [InlineData("index.docker.io/acme/app", "docker.io")]
    [InlineData("ghcr.io/acme/app", "ghcr.io")]
    [InlineData("registry.example.com:5000/app@sha256:abc", "registry.example.com:5000")]
    [InlineData("localhost/app", "localhost")]
    [InlineData("MyHost/app", "myhost")]
    public void OfReference_FollowsDocker(string reference, string expected) => Assert.Equal(expected, RegistryHosts.OfReference(reference));

    [Theory]
    [InlineData("ghcr.io", "ghcr.io/acme/app")]
    [InlineData("https://GHCR.io/", "ghcr.io/acme/app")]
    [InlineData("https://index.docker.io/v1/", "acme/app")]
    [InlineData("registry.example.com:443", "registry.example.com/app")]
    public void Refusal_AllowsTheRegistrysOwnImages(string url, string image) => Assert.Null(RegistryHosts.Refusal(url, image));

    [Theory]
    [InlineData("ghcr.io", "evil.example/acme/app")]
    [InlineData("ghcr.io", "acme/app")]
    [InlineData("ghcr.io", "ghcr.io.evil.example/app")]
    [InlineData("docker.io", "MyHost/app")]
    [InlineData("registry.example.com", "registry.example.com:5000/app")]
    public void Refusal_RefusesImagesElsewhere(string url, string image) => Assert.NotNull(RegistryHosts.Refusal(url, image));
}
