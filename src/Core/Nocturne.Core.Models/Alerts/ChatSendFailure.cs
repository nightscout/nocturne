using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// What a failed send of an alert to a chat platform says about the message and about another try.
/// <see cref="ChatRetry.NextAt"/> decides from it whether the alert is tried again.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChatSendFailure>))]
public enum ChatSendFailure
{
    /// <summary>The failure can pass, and the message may have arrived: no answer, or an answer that was lost.</summary>
    [EnumMember(Value = "unknown"), JsonStringEnumMemberName("unknown")]
    Unknown,

    /// <summary>The failure can pass, and the message certainly did not arrive.</summary>
    [EnumMember(Value = "not_sent"), JsonStringEnumMemberName("not_sent")]
    NotSent,

    /// <summary>The message was refused, such as by a person who blocked the bot, and another try gets the same answer.</summary>
    [EnumMember(Value = "refused"), JsonStringEnumMemberName("refused")]
    Refused,
}

/// <summary>When an alert that a chat platform did not get is tried again.</summary>
public static class ChatRetry
{
    internal static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When to try again after the failure at <paramref name="now"/>, the
    /// <paramref name="failures"/>th of the delivery, or null for never. A critical alert is tried again after
    /// any failure that can pass, so it can arrive twice; another only when it certainly did not arrive.
    /// </summary>
    public static DateTime? NextAt(ChatSendFailure failure, AlertRuleSeverity severity, int failures, DateTime now)
    {
        if (failure == ChatSendFailure.Refused
            || (failure == ChatSendFailure.Unknown && severity != AlertRuleSeverity.Critical))
            return null;

        var doublings = Math.Clamp(failures - 1, 0, 10);
        var wait = FirstWait * (1 << doublings);
        return now + (wait < LongestWait ? wait : LongestWait);
    }
}
