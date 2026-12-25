using System.Net;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Api.Tests.Deployments;

public sealed partial class DeploymentApiTests
{
    [RequiresDatabaseFact]
    public async Task References_to_shared_variables_are_filled_in_at_deploy_and_stay_secret()
    {
        Healthy();
        var t = await fixture.NewTenantAsync();
        var server = await t.CreateServerAsync(publicIp: "203.0.113.11");
        var (project, env) = await t.CreateProjectWithEnvironmentAsync();
        var secret = await t.Developer.CreateAsync("/api/v1/secrets", new { name = "db-password", value = "s3cr3t-pa55", projectId = project.Id() });
        await t.Developer.CreateAsync($"/api/v1/projects/{project.Id()}/variables", new { key = "DB_PASSWORD", secretId = secret.Id() });
        await t.Developer.CreateAsync($"/api/v1/projects/{project.Id()}/variables", new { key = "REGION", value = "eu" });
        var shared = await t.Developer.CreateAsync($"/api/v1/environments/{env}/variables", new { key = "DB_HOST", value = "db.internal" });
        Assert.Equal("{{environment.DB_HOST}}", shared["reference"]!.GetValue<string>());

        var app = await t.CreateApplicationAsync(env, server.Id());
        foreach (var (key, value) in new[]
        {
            ("PASSWORD", "{{project.DB_PASSWORD}}"),
            ("DATABASE_URL", "postgres://app:{{ project.DB_PASSWORD }}@{{environment.DB_HOST}}/app"),
            ("ZONE", "{{project.REGION}}-1"),
            ("TEMPLATE", "{{ .Values.name }}"),
        })
            await t.Developer.CreateAsync($"/api/v1/applications/{app.Id()}/env-vars", new { key, value });

        var done = await WaitForAsync((await DeployAsync(t, app.Id())).Id(), Finished, "deployment");

        Assert.True(done.Status == DeploymentStatus.Running, done.FailureReason);
        var vars = Transport.Commands.Select(c => c.Command).OfType<ContainerCreateCommand>().Single().Spec.Env!.ToDictionary(e => e.Name);
        Assert.Equal("s3cr3t-pa55", vars["PASSWORD"].Secret!.Value);
        Assert.Equal("postgres://app:s3cr3t-pa55@db.internal/app", vars["DATABASE_URL"].Secret!.Value);
        Assert.Equal("eu-1", vars["ZONE"].Plain);
        Assert.Equal("{{ .Values.name }}", vars["TEMPLATE"].Plain);
        Assert.DoesNotContain("s3cr3t-pa55", done.ConfigSnapshotJson);

        // The secret stays while a shared variable holds it.
        await (await t.Developer.DeleteAsync($"/api/v1/secrets/{secret.Id()}?confirm=db-password")).AssertProblemAsync(409, "secret.in_use");
    }

    [RequiresDatabaseFact]
    public async Task A_reference_to_a_variable_that_does_not_exist_fails_the_deployment()
    {
        Healthy();
        var (t, appId) = await ImageAppAsync();
        await t.Developer.CreateAsync($"/api/v1/applications/{appId}/env-vars", new { key = "A", value = "{{project.MISSING}}" });

        var done = await WaitForAsync((await DeployAsync(t, appId)).Id(), Finished, "deployment");

        Assert.Equal(DeploymentStatus.Failed, done.Status);
        Assert.Contains("{{project.MISSING}}", done.FailureReason);
    }

    [RequiresDatabaseFact]
    public async Task Shared_variables_are_scoped_and_referring_to_a_secret_one_needs_the_secrets_scope()
    {
        var (t, appId) = await ImageAppAsync();
        var (project, env) = await t.CreateProjectWithEnvironmentAsync();
        var secret = await t.Developer.CreateAsync("/api/v1/secrets", new { name = Tenant.Unique("s"), value = "v", projectId = project.Id() });
        var variables = $"/api/v1/projects/{project.Id()}/variables";
        var variable = await t.Developer.CreateAsync(variables, new { key = "TOKEN", secretId = secret.Id() });
        await t.Developer.CreateAsync(variables, new { key = "PLAIN", value = "p" });

        await (await t.Developer.PostAsync(variables, new { key = "TOKEN", value = "again" })).AssertProblemAsync(409, "shared_variable.already_exists");
        Assert.Equal(HttpStatusCode.Forbidden, (await t.Viewer.PostAsync(variables, new { key = "X", value = "y" })).StatusCode);
        var list = await t.Viewer.GetJsonAsync(variables);
        Assert.DoesNotContain("\"v\"", list.ToJsonString());

        // A secret of another project cannot be shared here.
        var (other, _) = await t.CreateProjectWithEnvironmentAsync();
        var foreign = await t.Developer.PostAsync($"/api/v1/projects/{other.Id()}/variables", new { key = "TOKEN", secretId = secret.Id() });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, foreign.StatusCode);

        // The test application lives in its own project; its environment's variables are what a reference reads.
        var appEnv = (await t.Developer.GetJsonAsync($"/api/v1/applications/{appId}"))["environmentId"]!.GetValue<string>();
        await t.Developer.CreateAsync($"/api/v1/environments/{appEnv}/variables", new { key = "PLAIN", value = "p" });
        await t.Developer.CreateAsync($"/api/v1/environments/{appEnv}/variables", new { key = "TOKEN", secretId = (await t.Developer.CreateAsync("/api/v1/secrets",
            new { name = Tenant.Unique("s"), value = "v", environmentId = appEnv })).Id() });
        var token = t.Token(OrganizationRole.Developer, "read", "write");
        await (await token.PostAsync($"/api/v1/applications/{appId}/env-vars", new { key = "B", value = "{{environment.TOKEN}}" }))
            .AssertProblemAsync(403, "auth.insufficient_scope");
        Assert.Equal(HttpStatusCode.Created, (await token.PostAsync($"/api/v1/applications/{appId}/env-vars", new { key = "C", value = "{{environment.PLAIN}}" })).StatusCode);

        var deleted = await t.Developer.DeleteAsync($"{variables}/{variable.Id()}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }
}
