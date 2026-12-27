using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     Whether it is not known that this source serves profiles at all. A failed read of them is then no
    ///     error until one has worked (<see cref="ProfilesReadBeforeAsync"/>), and the connector keeps whether
    ///     a profile ever came (<see cref="ConnectorVendorStateKeys.ProfileCame"/>).
    /// </summary>
    protected virtual bool MayServeNoProfiles => false;

    private async Task SyncProfilesAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, bool openEnded, TConfig config, CancellationToken cancellationToken)
    {
        var readAt = Clock.GetUtcNow().UtcDateTime;
        var wholeHistory = !openEnded || (!LookedUpRecently(ProfileHistoryCut, readAt) && await ReadStateBestEffortAsync(
            "read when the profile history was last read", (DateTime?)null,
            () => ResumeStampAsync(ProfileHistoryStamp, cancellationToken), cancellationToken) is null);

        IReadOnlyList<Profile>? profiles;
        bool cut;
        try
        {
            (profiles, cut) = await FetchProfilesAsync(wholeHistory, cancellationToken);
        }
        catch (Exception ex) when (MayServeNoProfiles
                                   && RefusedResult() is null
                                   && !ConnectorFaults.IsFinalRefusal(ex)
                                   && ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            await RememberProfileCameAsync(false, cancellationToken);
            if (await ProfilesReadBeforeAsync(cancellationToken))
                throw;

            _logger.LogWarning(ex,
                "[{ConnectorSource}] The profiles could not be read, and no read of them has worked yet; the sync goes on without them",
                ConnectorSource);
            return;
        }

        if (cut)
            _lookups.Remember(LookupSource, ProfileHistoryCut, readAt + LookUpAgainAfter);

        // A document that names no store holds no basal rates, and nothing of it is stored.
        if (MayServeNoProfiles)
            await RememberProfileCameAsync(profiles?.Any(profile => profile.Store is { Count: > 0 }) == true, cancellationToken);

        var published = await PublishRecordTypeAsync(result, activeTypes,
            profiles?.ToList() ?? [], config, cancellationToken);

        if (wholeHistory && !cut && profiles is not null && (published || profiles.Count == 0))
            await WriteStateBestEffortAsync(
                "record that the profile history was read",
                () => SetResumeStampAsync(ProfileHistoryStamp, readAt, cancellationToken),
                cancellationToken);
    }

    /// <summary>
    ///     Whether a read of the profiles has worked: its stamp is set, or a profile of this source is stored,
    ///     which still tells after a cursor reset cleared the stamp. True as well when the store cannot say, so
    ///     that a failed read shows.
    /// </summary>
    private async Task<bool> ProfilesReadBeforeAsync(CancellationToken cancellationToken) =>
        Publisher is not { IsAvailable: true }
        || await ReadStateBestEffortAsync(
            "read whether a read of the profiles has worked", true,
            async () => await ResumeStampAsync(ProfileHistoryStamp, cancellationToken) is not null
                        || await HoldsProfileAsync(cancellationToken),
            cancellationToken);

    private async Task<bool> HoldsProfileAsync(CancellationToken cancellationToken) =>
        Publisher is { IsAvailable: true } publisher
        && await publisher.Metadata.HoldsProfileAsync(ConnectorSource, cancellationToken);

    /// <summary>
    ///     Keeps whether a profile ever came from the source. Once one did, that stays, whatever later reads bring.
    /// </summary>
    private Task RememberProfileCameAsync(bool came, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record whether a profile came",
            async () =>
            {
                var known = await VendorStateAsync<bool?>(ConnectorVendorStateKeys.ProfileCame, cancellationToken);
                if (known == true || known == came)
                    return;

                await SetVendorStateAsync(
                    ConnectorVendorStateKeys.ProfileCame, came || await HoldsProfileAsync(cancellationToken), cancellationToken);
            },
            cancellationToken);
}
