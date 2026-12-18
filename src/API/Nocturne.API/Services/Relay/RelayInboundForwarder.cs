using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Authorization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Hands each <c>inbound</c> frame the relay sends (a Discord command or button press, wire protocol
/// v1.4 section 2) to the bot in the web app, which answers it through
/// <see cref="RelayDiscordSender"/>. A <c>link_proof</c> on the frame is kept here for the link
/// directory (<see cref="RelayDirectorySync"/>) and never goes to the web app.
/// </summary>
/// <remarks>
/// A frame the web app does not take is dropped: the relay answers the person itself when no reply
/// comes within 15 seconds, so a retry later than that reaches no one.
/// </remarks>
public sealed class RelayInboundForwarder(
    RelayChat chat,
    IRelayDiscordStore store,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<RelayInboundForwarder> logger) : BackgroundService
{
    /// <summary>The web app's route for relayed interactions.</summary>
    public const string InboundPath = "/api/v4/bot/relay/inbound";

    /// <summary>How long the web app has to take a frame: well inside the relay's 15 seconds.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a proof is kept: the relay's 15 minutes less a margin, so the directory never sends
    /// one that expires on its way.
    /// </summary>
    internal static readonly TimeSpan ProofKeptFor = TimeSpan.FromMinutes(14);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var frame in chat.InboundFrames.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ForwardAsync(frame, stoppingToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, stoppingToken))
            {
                // A failure here must never stop the host, which would stop every alert with it.
                logger.LogError(ex, "Handing a relayed Discord interaction to the bot failed");
            }
        }
    }

    internal async Task ForwardAsync(JsonElement frame, CancellationToken ct)
    {
        if (RelayInbound.Read(frame) is not { } inbound)
        {
            logger.LogWarning("Dropped an inbound frame from the relay that is not a Discord interaction this instance reads");
            return;
        }

        if (inbound.LinkProof is { Length: > 0 and <= RelayDiscordStore.MaxProofLength } proof)
        {
            try
            {
                if (KeptUntil(proof, inbound.UserId, time.GetUtcNow()) is { } keptUntil)
                {
                    await store.SaveProofAsync(new RelayLinkProof(inbound.UserId, proof, keptUntil), ct);
                    chat.WakeDirectory();
                }
                else
                {
                    logger.LogWarning("Dropped a relay link proof that is not for the person who sent the command, or has expired");
                }
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogError(ex, "Could not keep the relay's link proof for a Discord user; they must run /connect again");
            }
        }

        var webUrl = configuration["WEB_URL"];
        var instanceKeyDigest = InstanceKeyDigest.Resolve(configuration);
        if (string.IsNullOrEmpty(webUrl) || string.IsNullOrEmpty(instanceKeyDigest))
        {
            logger.LogError("WEB_URL or the instance key is not configured; a relayed Discord interaction cannot reach the bot");
            return;
        }

        using var timeout = new CancellationTokenSource(Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var client = httpClientFactory.CreateClient(ChatBotProvider.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{webUrl.TrimEnd('/')}{InboundPath}")
            {
                Content = JsonContent.Create(inbound.ForBot),
            };
            request.Headers.Add(ServiceNames.Headers.InstanceKey, instanceKeyDigest);
            request.Headers.Add(ServiceNames.Headers.InstanceService, ServiceNames.NocturneApi);
            using var response = await client.SendAsync(request, linked.Token);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("The bot refused a relayed Discord interaction with {Status}", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Could not hand a relayed Discord interaction to the bot");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning("The bot did not take a relayed Discord interaction within {Timeout}", Timeout);
        }
    }

    /// <summary>
    /// Until when a proof from the relay is kept: the earlier of its <c>exp</c> and
    /// <see cref="ProofKeptFor"/> from now. Null for one whose <c>sub</c> is not
    /// <paramref name="userId"/> or that has expired. Its signature is the relay's to check when the
    /// directory sends it back.
    /// </summary>
    internal static DateTimeOffset? KeptUntil(string proof, string userId, DateTimeOffset now)
    {
        if (!RelayJose.TryRead<ProofBody>(proof, RelayProtocol.LinkClaimType, null, out _, out var body)
            || body.Sub != userId)
            return null;

        var expires = DateTimeOffset.FromUnixTimeSeconds(body.Exp);
        var kept = now + ProofKeptFor;
        return expires <= now ? null : expires < kept ? expires : kept;
    }

    private sealed record ProofBody
    {
        [System.Text.Json.Serialization.JsonPropertyName("sub")]
        public string? Sub { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("exp")]
        public long Exp { get; init; }
    }
}

/// <summary>An <c>inbound</c> frame this instance reads: the frame for the bot, and the proof kept back from it.</summary>
public sealed record RelayInbound(string UserId, string? LinkProof, JsonObject ForBot)
{
    public static RelayInbound? Read(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object
            || JsonNode.Parse(frame.GetRawText()) is not JsonObject body
            || Text(body, "platform") != RelayProtocol.DiscordPlatform
            || Text(body, "kind") is not ("command" or "component")
            || Text(body, "interaction") is not { Length: > 0 and <= 64 }
            || body["user"] is not JsonObject user
            || Text(user, "id") is not { } userId
            || !RelayDiscordIds.IsSnowflake(userId)
            || body["channel"] is not JsonObject)
            return null;

        var proof = Text(body, "link_proof");
        body.Remove("link_proof");
        body.Remove("type");
        return new RelayInbound(userId, proof, body);
    }

    private static string? Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
