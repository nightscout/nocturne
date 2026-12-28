using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Keeps the Discord links the relay holds for this instance (wire protocol v1.4 section 5) to what
/// this instance holds: a Discord user the relay routes here who is linked to no site here is
/// removed, and a user linked here whose proof is held is added. It also records each hello's
/// <c>discord</c> block where every replica reads it.
/// </summary>
/// <remarks>
/// It acts only in the process whose socket the relay greeted. A link here with no proof held is
/// not added: the relay takes a link only with its own proof (from <c>/connect</c> in chat or the
/// relayed sign-in with Discord), and a proof expires after 15 minutes.
/// </remarks>
public sealed class RelayDirectorySync(
    RelayChat chat,
    IRelayDiscordStore store,
    IRelayDiscordLinkNotices notices,
    TimeProvider time,
    ILogger<RelayDirectorySync> logger) : BackgroundService
{
    /// <summary>How often the directory is compared when nothing wakes it.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>The longest a link frame waits for its answer, the socket's reconnect included.</summary>
    private static readonly TimeSpan FrameDeadline = TimeSpan.FromSeconds(40);

    private int _savedHello;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAsync(stoppingToken);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogError(ex, "Could not compare the relay's Discord links with this instance's");
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, stoppingToken))
            {
                // A failure here must never stop the host, which would stop every alert with it.
                logger.LogError(ex, "Comparing the relay's Discord links failed");
            }

            await chat.WaitForDirectoryChangeAsync(Interval, stoppingToken);
        }
    }

    internal async Task SyncAsync(CancellationToken ct)
    {
        if (chat.Snapshot() is not var (hellos, discord))
            return;

        if (hellos != _savedHello)
        {
            await store.SaveHelloAsync(discord, ct);
            _savedHello = hellos;
        }

        if (discord is null)
            return;

        var linked = await store.LinkedUsersAsync(ct);
        foreach (var user in discord.Links.Where(u => !linked.Contains(u)).ToList())
        {
            var answer = await SendAsync(RelayProtocol.Frames.LinkRemove, w =>
            {
                w.WriteString("platform", RelayProtocol.DiscordPlatform);
                w.WriteString("user_id", user);
            }, ct);
            if (answer.Ok)
                chat.Update(d => d with { Links = [.. d.Links.Where(u => u != user)] });
            else
                logger.LogWarning("The relay did not remove a Discord link this instance no longer holds: {Error}", answer.Error);
        }

        var links = chat.Discord?.Links.ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var proof in await store.ReadProofsAsync(time.GetUtcNow(), ct))
        {
            if (links.Contains(proof.UserId))
            {
                await store.DeleteProofAsync(proof.UserId, ct);
                await notices.ClearLinkedAsync(proof.UserId, ct);
                continue;
            }

            if (!linked.Contains(proof.UserId))
                continue;

            var answer = await SendAsync(RelayProtocol.Frames.LinkAdd, w =>
            {
                w.WriteString("platform", RelayProtocol.DiscordPlatform);
                w.WriteString("proof", proof.Proof);
            }, ct);
            if (answer.Ok)
            {
                chat.Update(d => d with { Links = [.. d.Links.Append(proof.UserId).Distinct(StringComparer.Ordinal)] });
                await store.DeleteProofAsync(proof.UserId, ct);
                await notices.ClearLinkedAsync(proof.UserId, ct);
            }
            else if (answer.Error is RelayProtocol.ChatErrors.InvalidProof or RelayProtocol.ChatErrors.LimitReached)
            {
                logger.LogWarning("The relay refused a Discord link with {Error}; the person must link again", answer.Error);
                await store.DeleteProofAsync(proof.UserId, ct);
            }
            else
            {
                logger.LogWarning("The relay did not take a Discord link yet: {Error}", answer.Error);
            }
        }
    }

    private Task<RelayChatAnswer> SendAsync(string type, Action<Utf8JsonWriter> body, CancellationToken ct) =>
        chat.RequestAsync(type, $"l-{Guid.CreateVersion7():N}", body, control: true, FrameDeadline, ct);
}
