using System.Net;
using System.Text.Json.Nodes;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Infrastructure.Notifications;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Tests.Notifications;

/// <summary>Discord, Slack and Telegram channels: what is accepted, what is stored, and what is posted where.</summary>
[Collection(NotificationsCollection.Name)]
public sealed class ChatChannelTests(NotificationsFixture fixture)
{
    private const string DiscordUrl = "https://discord.com/api/webhooks/123456/abcDEF-secret-part";
    private const string BotToken = "123456789:fake_telegram_token_for_tests_00";

    private static NotificationPayload Payload() => new()
    {
        Type = NotificationEvents.ServerUnreachable, Kind = NotificationKinds.Opened, Severity = AlertSeverity.Critical,
        Title = "Server <!channel> @everyone is down", Message = "No session.", ResourceType = "server", Path = "/servers/abc",
        Details = new Dictionary<string, string> { ["resource"] = "web-1", ["apiToken"] = "tok-should-not-show" },
    };

    [Theory]
    [InlineData(NotificationChannelKind.Discord, DiscordUrl, true)]
    [InlineData(NotificationChannelKind.Discord, "https://discord.com.evil.example/api/webhooks/1/a", false)]
    [InlineData(NotificationChannelKind.Discord, "http://discord.com/api/webhooks/1/a", false)]
    [InlineData(NotificationChannelKind.Discord, "https://user@discord.com/api/webhooks/1/a", false)]
    [InlineData(NotificationChannelKind.Discord, "https://discord.com:8443/api/webhooks/1/a", false)]
    [InlineData(NotificationChannelKind.Discord, "https://discord.com/api/webhooks/", false)]
    [InlineData(NotificationChannelKind.Slack, "https://hooks.slack.com/services/T0/B0/xyz", true)]
    [InlineData(NotificationChannelKind.Slack, "https://hooks.example.com/services/T0/B0/xyz", false)]
    public void Only_the_services_own_webhook_addresses_are_accepted(NotificationChannelKind kind, string url, bool ok) =>
        Assert.Equal(ok, ChatChannelPolicy.CheckWebhookUrl(kind, url) is null);

    [Fact]
    public void Messages_cannot_ping_anyone_and_carry_no_sensitive_details()
    {
        var discord = NotificationMessageBuilder.ChatJson(NotificationChannelKind.Discord, Payload(), "https://ae.example.com", null);
        var slack = NotificationMessageBuilder.ChatJson(NotificationChannelKind.Slack, Payload(), "https://ae.example.com", null);
        var telegram = NotificationMessageBuilder.ChatJson(NotificationChannelKind.Telegram, Payload(), "https://ae.example.com", "-100123");

        Assert.Empty(JsonNode.Parse(discord)!["allowed_mentions"]!["parse"]!.AsArray());
        var text = JsonNode.Parse(slack)!["text"]!.GetValue<string>();
        Assert.Contains("&lt;!channel&gt;", text);
        Assert.Contains("<https://ae.example.com/servers/abc|Open in Aethera>", text);
        Assert.Equal("-100123", JsonNode.Parse(telegram)!["chat_id"]!.GetValue<string>());
        Assert.Null(JsonNode.Parse(telegram)!["parse_mode"]);
        foreach (var body in new[] { discord, slack, telegram }) Assert.DoesNotContain("tok-should-not-show", body);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public List<(string Url, string Body)> Calls { get; } = [];

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(Status);
        }
    }

    [RequiresDatabaseFact]
    public async Task Chat_channels_keep_their_credential_secret_and_post_to_their_service()
    {
        var recorder = new Recorder();
        var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<WebhookSender>();
            services.AddSingleton(sp => new WebhookSender(new HttpClient(recorder), sp.GetRequiredService<IOptions<NotificationOptions>>()));
        }));
        var tenant = new Tenant(factory, await factory.SeedIdentityAsync(OrganizationRole.Owner));
        const string channels = "/api/v1/notification-channels";

        var bad = await tenant.Admin.PostAsync(channels, Json.Body(new { name = "x", kind = "discord", webhookUrl = "https://example.com/hook" }));
        Assert.Contains(("/webhookUrl", "pattern"), await bad.ValidationErrorsAsync());

        var discord = await tenant.Admin.CreateAsync(channels, new { name = "d", kind = "discord", webhookUrl = DiscordUrl });
        var telegram = await tenant.Admin.CreateAsync(channels, new { name = "t", kind = "telegram", botToken = BotToken, chatId = "-100123" });
        foreach (var channel in new[] { discord, telegram })
        {
            Assert.True(channel["hasWebhookSecret"]!.GetValue<bool>());
            Assert.Null(channel["webhookSecret"]);
            Assert.Null(channel["webhookUrl"]);
            Assert.DoesNotContain("secret-part", channel.ToJsonString());
            Assert.DoesNotContain(BotToken, channel.ToJsonString());
        }

        Assert.True((await (await tenant.Admin.PostAsync($"{channels}/{discord.Id()}/test", Json.Body(new { }))).ReadAsync())["ok"]!.GetValue<bool>());
        Assert.True((await (await tenant.Admin.PostAsync($"{channels}/{telegram.Id()}/test", Json.Body(new { }))).ReadAsync())["ok"]!.GetValue<bool>());
        Assert.Equal(DiscordUrl, recorder.Calls[0].Url);
        Assert.Equal($"https://api.telegram.org/bot{BotToken}/sendMessage", recorder.Calls[1].Url);

        // A refusal is reported without the credential.
        recorder.Status = HttpStatusCode.NotFound;
        var failed = await (await tenant.Admin.PostAsync($"{channels}/{telegram.Id()}/test", Json.Body(new { }))).ReadAsync();
        Assert.False(failed["ok"]!.GetValue<bool>());
        Assert.DoesNotContain(BotToken, failed.ToJsonString());

        // A new URL is a new version of the same secret, not a new column.
        var patch = await tenant.Admin.PatchAsync($"{channels}/{discord.Id()}", Json.Body(new { webhookUrl = DiscordUrl + "2" }));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        Assert.DoesNotContain("secret-part", (await patch.ReadAsync()).ToJsonString());
        recorder.Status = HttpStatusCode.OK;
        await tenant.Admin.PostAsync($"{channels}/{discord.Id()}/test", Json.Body(new { }));
        Assert.Equal(DiscordUrl + "2", recorder.Calls[^1].Url);
    }
}
