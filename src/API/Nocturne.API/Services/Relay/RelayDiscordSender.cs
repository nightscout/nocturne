using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// A Discord send the bot asks the relay to make (wire protocol v1.4 section 3), in the shape of the
/// <c>send</c> frame less its <c>type</c>.
/// </summary>
public sealed class RelayDiscordSendRequest
{
    /// <summary>
    /// The frame id: the relay sends a repeated id once (for 10 minutes). The bot sets it so that a
    /// send it repeats after a failure it could not read is not posted twice; one is made when absent.
    /// </summary>
    public string? Id { get; set; }

    public string Op { get; set; } = string.Empty;

    /// <summary>For <c>message.create</c>: a linked user's direct message, or a channel in a registered server.</summary>
    public RelayDiscordTarget? To { get; set; }

    /// <summary><c>alert</c> or <c>command</c>; only <c>message.create</c> may be an alert.</summary>
    public string? Priority { get; set; }

    /// <summary>For <c>interaction.reply</c>: the relay's reference for the interaction.</summary>
    public string? Interaction { get; set; }

    /// <summary>For <c>interaction.reply</c>: whether a follow-up is seen only by the person.</summary>
    public bool? Ephemeral { get; set; }

    /// <summary>For <c>message.edit</c> and <c>message.delete</c>.</summary>
    public string? MessageId { get; set; }

    /// <summary>
    /// Discord's create-message shape, limited to <c>content</c>, <c>embeds</c>, <c>components</c>
    /// and <c>allowed_mentions</c>; none for <c>message.delete</c>.
    /// </summary>
    public JsonElement? Message { get; set; }
}

public sealed class RelayDiscordTarget
{
    public string? User { get; set; }

    public string? Channel { get; set; }
}

/// <summary>What the relay answered a send with (wire protocol v1.4 section 4), never Discord's own text.</summary>
public sealed class RelayDiscordSendResult
{
    public bool Ok { get; set; }

    public string? MessageId { get; set; }

    public string? ChannelId { get; set; }

    /// <summary>The relay's error code, or <c>not_connected</c> when no socket answered.</summary>
    public string? Error { get; set; }

    /// <summary>Whether the relay, not the destination, failed the send (<see cref="RelayProtocol.ChatErrors.IsRelayFault"/>).</summary>
    public bool RelayFault { get; set; }

    /// <summary>For <c>invalid_message</c>: the JSON path that broke a rule.</summary>
    public string? Field { get; set; }

    /// <summary>For <c>rate_limited</c>: <c>alert</c>, <c>command</c> or <c>daily</c>.</summary>
    public string? Scope { get; set; }

    public long? RetryAfterMs { get; set; }

    /// <summary>For <c>discord_refused</c>: Discord's HTTP status.</summary>
    public int? Status { get; set; }

    /// <summary>For <c>discord_refused</c>: Discord's numeric error code, e.g. 50007 for closed direct messages.</summary>
    public int? Code { get; set; }

    internal static RelayDiscordSendResult Refused(string error, string? field = null) =>
        new() { Ok = false, Error = error, Field = field, RelayFault = RelayProtocol.ChatErrors.IsRelayFault(error) };
}

/// <summary>
/// Sends the bot's Discord messages through the relay socket of this process (wire protocol v1.4
/// sections 3, 4 and 6): checks the request, sends it as a <c>send</c> frame, and waits for the
/// relay's answer, sending it again when the relay asks for a short wait.
/// </summary>
/// <remarks>
/// Everything finishes within <see cref="Deadline"/>, so an urgent alert's send has an answer before
/// the 60-second bound that makes it fall back (<see cref="Alerts.RelayDeliveryWatch.Bound"/>).
/// A send the relay refused for its budget was not remembered there, so it goes again with the same id.
/// </remarks>
public sealed class RelayDiscordSender(RelayChat chat, TimeProvider time, ILogger<RelayDiscordSender> logger)
{
    /// <summary>The longest a send waits for an answer, retries for the relay's budget included.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);

    private static readonly HashSet<string> MessageFields = new(StringComparer.Ordinal)
    {
        "content", "embeds", "components", "allowed_mentions",
    };

    public async Task<RelayDiscordSendResult> SendAsync(RelayDiscordSendRequest request, CancellationToken ct)
    {
        if (Check(request) is { } refusal)
            return refusal;

        var id = request.Id ?? $"s-{Guid.CreateVersion7():N}";
        if (RelaySocketSession.WriteFrame(RelayProtocol.Frames.Send, id, writer => Write(writer, request)).Length
            > RelaySocketSession.MaxFrameBytes)
            return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "message");

        var started = time.GetTimestamp();
        while (true)
        {
            var left = Deadline - time.GetElapsedTime(started);
            var answer = await chat.RequestAsync(RelayProtocol.Frames.Send, id, writer => Write(writer, request), control: false, left, ct);
            left = Deadline - time.GetElapsedTime(started);
            if (answer is { Ok: false, Error: RelayProtocol.ChatErrors.RateLimited or RelayProtocol.ChatErrors.Busy }
                && answer.RetryAfterMs is { } wait && TimeSpan.FromMilliseconds(wait) < left - TimeSpan.FromSeconds(1))
            {
                logger.LogInformation("The relay asked the send {Id} to wait {Wait} ms ({Error})", id, wait, answer.Error);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(wait, 1)), time, ct);
                continue;
            }

            return Result(answer);
        }
    }

    private static RelayDiscordSendResult? Check(RelayDiscordSendRequest request)
    {
        if (request.Id is { } id && !RelayDiscordIds.IsFrameId(id))
            return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "id");
        if (!RelayProtocol.SendOps.All.Contains(request.Op))
            return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.Unsupported);

        var priority = request.Priority ?? RelayProtocol.Priorities.Command;
        if (priority is not (RelayProtocol.Priorities.Alert or RelayProtocol.Priorities.Command)
            || priority == RelayProtocol.Priorities.Alert && request.Op != RelayProtocol.SendOps.MessageCreate)
            return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "priority");

        switch (request.Op)
        {
            case RelayProtocol.SendOps.MessageCreate:
                var user = request.To?.User;
                var channel = request.To?.Channel;
                if ((user is null) == (channel is null) || !RelayDiscordIds.IsSnowflake(user ?? channel))
                    return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "to");
                break;
            case RelayProtocol.SendOps.InteractionReply:
                if (request.Interaction is not { Length: > 0 and <= 64 })
                    return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "interaction");
                break;
            default:
                if (!RelayDiscordIds.IsSnowflake(request.MessageId))
                    return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "message_id");
                break;
        }

        if (request.Op == RelayProtocol.SendOps.MessageDelete)
            return null;
        if (request.Message is not { ValueKind: JsonValueKind.Object } message)
            return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, "message");
        foreach (var property in message.EnumerateObject())
        {
            if (!MessageFields.Contains(property.Name))
                return RelayDiscordSendResult.Refused(RelayProtocol.ChatErrors.InvalidMessage, $"message.{property.Name}");
        }

        return null;
    }

    /// <summary>The frame's fields after <c>type</c> and <c>id</c>, only those its <c>op</c> takes.</summary>
    private static void Write(Utf8JsonWriter writer, RelayDiscordSendRequest request)
    {
        writer.WriteString("op", request.Op);
        switch (request.Op)
        {
            case RelayProtocol.SendOps.MessageCreate:
                writer.WriteStartObject("to");
                if (request.To!.User is { } user)
                    writer.WriteString("user", user);
                else
                    writer.WriteString("channel", request.To.Channel);
                writer.WriteEndObject();
                break;
            case RelayProtocol.SendOps.InteractionReply:
                writer.WriteString("interaction", request.Interaction);
                writer.WriteBoolean("ephemeral", request.Ephemeral == true);
                break;
            default:
                writer.WriteString("message_id", request.MessageId);
                break;
        }

        writer.WriteString("priority", request.Priority ?? RelayProtocol.Priorities.Command);
        if (request.Op != RelayProtocol.SendOps.MessageDelete)
        {
            writer.WritePropertyName("message");
            request.Message!.Value.WriteTo(writer);
        }
    }

    private static RelayDiscordSendResult Result(RelayChatAnswer answer)
    {
        if (answer.Ok)
        {
            return new RelayDiscordSendResult
            {
                Ok = true,
                MessageId = Text(answer.Frame, "message_id"),
                ChannelId = Text(answer.Frame, "channel_id"),
            };
        }

        var error = answer.Error ?? RelayProtocol.ChatErrors.Timeout;
        return new RelayDiscordSendResult
        {
            Ok = false,
            Error = error,
            RelayFault = RelayProtocol.ChatErrors.IsRelayFault(error),
            Field = Text(answer.Frame, "field"),
            Scope = Text(answer.Frame, "scope"),
            RetryAfterMs = answer.RetryAfterMs,
            Status = Number(answer.Frame, "status"),
            Code = Number(answer.Frame, "code"),
        };
    }

    private static string? Text(JsonElement frame, string name) =>
        frame.ValueKind == JsonValueKind.Object && frame.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Number(JsonElement frame, string name) =>
        frame.ValueKind == JsonValueKind.Object && frame.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : null;
}
