using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aethera.Domain;

namespace Aethera.Infrastructure.Notifications;

/// <summary>
/// The chat destinations (Discord, Slack, Telegram). Each has one fixed public host, so a channel can never be pointed anywhere else. What
/// authorizes a post (the incoming-webhook URL, or the bot token) is a credential and is stored as a managed secret.
/// </summary>
public static partial class ChatChannelPolicy
{
    private static readonly string[] DiscordHosts = ["discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com"];

    [GeneratedRegex(@"^\d{3,20}:[A-Za-z0-9_-]{30,100}$")]
    private static partial Regex BotToken();

    [GeneratedRegex(@"^(-?\d{1,20}|@[A-Za-z][A-Za-z0-9_]{3,31})$")]
    private static partial Regex ChatId();

    public static bool IsChat(NotificationChannelKind kind) =>
        kind is NotificationChannelKind.Discord or NotificationChannelKind.Slack or NotificationChannelKind.Telegram;

    public static bool IsBotToken(string? value) => value is not null && BotToken().IsMatch(value.Trim());

    public static bool IsChatId(string? value) => value is not null && ChatId().IsMatch(value.Trim());

    /// <summary>Null when <paramref name="url"/> is an incoming webhook of <paramref name="kind"/>, else why not. Never repeats the URL.</summary>
    public static string? CheckWebhookUrl(NotificationChannelKind kind, string? url)
    {
        var (service, hosts, path) = kind == NotificationChannelKind.Discord
            ? ("Discord", DiscordHosts, "/api/webhooks/")
            : ("Slack", new[] { "hooks.slack.com" }, "/services/");
        return Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith(path, StringComparison.Ordinal) && uri.AbsolutePath.Length > path.Length
            ? null
            : $"Use the incoming webhook URL from {service}: https://{hosts[0]}{path}...";
    }
}

public static partial class NotificationMessageBuilder
{
    private const int MaxChatText = 1500;
    private const int MaxChatDetails = 10;

    /// <summary>The JSON body for a chat channel. Text from an event can never mention people or a whole channel.</summary>
    public static string ChatJson(NotificationChannelKind kind, NotificationPayload p, string? publicUrl, string? chatId)
    {
        var link = LinkOf(p, publicUrl);
        var details = SafeDetails(p.Details);
        var status = p.Kind switch
        {
            NotificationKinds.Resolved => "Resolved",
            NotificationKinds.Reminder => "Still open",
            NotificationKinds.Test => "Test",
            _ => p.Severity.ToString(),
        };
        var facts = new List<(string Name, string Value)> { ("Status", status), ("Event", p.Type) };
        if (details.TryGetValue("resource", out var resource)) facts.Add(("Resource", resource));
        else if (p.ResourceType is not null) facts.Add(("Resource", $"{p.ResourceType} {p.ResourceId}".Trim()));
        facts.AddRange(details.Where(d => d.Key != "resource").Take(MaxChatDetails).Select(d => (d.Key, d.Value)));

        var title = Cut(p.Title, 200);
        var message = string.IsNullOrWhiteSpace(p.Message) ? null : Cut(p.Message, MaxChatText);
        object body = kind switch
        {
            NotificationChannelKind.Discord => new
            {
                username = "Aethera",
                allowed_mentions = new { parse = Array.Empty<string>() },
                embeds = new[]
                {
                    new
                    {
                        title,
                        description = message,
                        url = link,
                        color = p.Kind == NotificationKinds.Resolved ? 0x3f8f2b : p.Severity switch
                        {
                            AlertSeverity.Critical => 0xc0392b,
                            AlertSeverity.Warning => 0xb7791f,
                            _ => 0x4a5568,
                        },
                        fields = facts.Select(f => new { name = Cut(f.Name, 100), value = Cut(f.Value.Length == 0 ? "-" : f.Value, 300), inline = true }).ToArray(),
                        timestamp = p.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    },
                },
            },
            NotificationChannelKind.Slack => new { text = SlackText(title, message, facts, link) },
            NotificationChannelKind.Telegram => new
            {
                chat_id = chatId,
                // No parse_mode: the text is shown as it is, so nothing in it needs escaping.
                text = Cut(PlainText(title, message, facts, link), 4000),
                disable_web_page_preview = true,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a chat channel."),
        };
        return JsonSerializer.Serialize(body, ChatJsonOptions);
    }

    private static readonly JsonSerializerOptions ChatJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = null,
    };

    private static string PlainText(string title, string? message, IReadOnlyList<(string Name, string Value)> facts, string? link)
    {
        var text = new StringBuilder(title);
        if (message is not null) text.Append('\n').Append(message);
        foreach (var (name, value) in facts) text.Append('\n').Append(name).Append(": ").Append(Cut(value, 300));
        if (link is not null) text.Append('\n').Append(link);
        return text.ToString();
    }

    private static string SlackText(string title, string? message, IReadOnlyList<(string Name, string Value)> facts, string? link)
    {
        // Slack reads <...> as links and mentions: escaping these three turns that off.
        static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        var text = new StringBuilder("*").Append(Escape(title)).Append('*');
        if (message is not null) text.Append('\n').Append(Escape(message));
        foreach (var (name, value) in facts) text.Append('\n').Append(Escape(name)).Append(": ").Append(Escape(Cut(value, 300)));
        if (link is not null) text.Append("\n<").Append(link).Append("|Open in Aethera>");
        return text.ToString();
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}
