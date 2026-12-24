using Aethera.Domain;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests;

/// <summary>The <c>AddGitCredentialHost</c> migration binds an existing credential only when its server is beyond doubt.</summary>
public sealed class GitCredentialHostMigrationTests
{
    private const string Before = "20261127172941_AddTwoFactorAndImageTag";

    [RequiresDatabaseFact]
    public async Task Backfill_UsesTheApplications_AndLeavesDoubtfulCredentialsUnbound()
    {
        await using var database = await TestDatabase.CreateAsync();
        Assert.NotNull(database);
        await using var services = TestDatabaseFixture.BuildServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();

        var org = new Organization { Name = "O", Slug = "o" };
        var project = new Project { Organization = org, Name = "P", Slug = "p" };
        var environment = new ProjectEnvironment { Project = project, Name = "prod", Slug = "prod" };
        var server = new Server { OrganizationId = org.Id, Name = "s", Host = "s.example.com" };
        db.AddRange(org, project, environment, server);

        var credentials = new Dictionary<string, GitCredential>();
        GitCredential Credential(string name, GitProvider provider, params string[] urls)
        {
            var secret = new Secret { OrganizationId = org.Id, Name = $"git/{name}" };
            var credential = new GitCredential { OrganizationId = org.Id, Name = name, Provider = provider, SecretId = secret.Id };
            db.AddRange(secret, credential);
            foreach (var (url, i) in urls.Select((u, i) => (u, i)))
            {
                var app = new Application { EnvironmentId = environment.Id, ServerId = server.Id, Name = $"{name}-{i}", Slug = $"{name}-{i}" };
                app.GitSource = new GitSource { ApplicationId = app.Id, RepositoryUrl = url, GitCredentialId = credential.Id };
                db.Add(app);
            }

            return credentials[name] = credential;
        }

        Credential("mixed-forms", GitProvider.Generic, "https://GitHub.com/a/b.git", "git@github.com:a/c.git", "ssh://git@github.com:22/a/d");
        Credential("self-hosted", GitProvider.GitHub, "https://git.example.com:8443/a/b");
        Credential("plain-http", GitProvider.Generic, "http://git.lan:3000/a/b");
        Credential("two-hosts", GitProvider.GitHub, "https://github.com/a/b", "https://evil.example/a/b");
        Credential("unused-github", GitProvider.GitHub);
        Credential("unused-generic", GitProvider.Generic);
        await db.SaveChangesAsync();

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before);
        await migrator.MigrateAsync();

        db.ChangeTracker.Clear();
        var hosts = await db.GitCredentials.AsNoTracking().ToDictionaryAsync(c => c.Name, c => c.Host);
        Assert.Equal("github.com", hosts["mixed-forms"]);
        Assert.Equal("git.example.com:8443", hosts["self-hosted"]);
        Assert.Equal("http://git.lan:3000", hosts["plain-http"]);
        Assert.Null(hosts["two-hosts"]);
        Assert.Equal("github.com", hosts["unused-github"]);
        Assert.Null(hosts["unused-generic"]);
    }
}
