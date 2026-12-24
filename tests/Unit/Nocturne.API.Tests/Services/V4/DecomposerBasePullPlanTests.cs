using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Only what was read from Nightscout, by a pull or an import, is weighed against what write-back sent, and only
/// that is looked up in a table that no uploader names but by a legacy id the upserts match unaided.
/// </summary>
[Trait("Category", "Unit")]
public class DecomposerBasePullPlanTests
{
    private sealed class Planner() : DecomposerBase(NullLogger.Instance)
    {
        public List<string> Asked { get; } = [];

        private KeyedTable Table(string name, bool pulledOnly) => new(
            (ids, _) =>
            {
                Asked.Add($"{name} held");
                return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(ids, StringComparer.Ordinal));
            },
            [],
            (_, _, _) => Task.FromResult(Enumerable.Empty<UnkeyedOwnId>()),
            (_, _) => Task.FromResult(Enumerable.Empty<(string, Guid?)>()),
            (_, _) => Task.FromResult(0),
            (ids, _, _) =>
            {
                Asked.Add($"{name} sent");
                return Task.FromResult<IEnumerable<WriteBackSendable>>([.. ids.Select(id => new WriteBackSendable(id, "other-app", null))]);
            },
            PulledOnly: pulledOnly);

        public async Task<PulledCopy> CopyOfAsync(Entry document) =>
            (await PlanStoredIdentitiesAsync(
                [document], [Table("records", false), Table("spans", true)], CancellationToken.None, _ => true))[document].Copy;
    }

    [Fact]
    public async Task AnUploadIsLookedUpOnlyWhereAnUploaderNamesARecord_AndIsNeverAnEcho()
    {
        var planner = new Planner();

        var copy = await planner.CopyOfAsync(new Entry { Id = "entry-1", Type = "sgv", Mills = 1_780_000_000_000 });

        copy.Should().Be(PulledCopy.Unsent);
        planner.Asked.Should().Equal("records held");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADocumentReadFromNightscoutIsLookedUpEverywhere_AndACopyOfARecordWriteBackMayHaveSentIsItsEcho(bool import)
    {
        var planner = new Planner();

        PulledCopy copy;
        using (import ? NightscoutImport.Begin() : NightscoutPull.Begin())
            copy = await planner.CopyOfAsync(new Entry { Id = "entry-1", Type = "sgv", Mills = 1_780_000_000_000 });

        copy.Should().Be(PulledCopy.Echo);
        planner.Asked.Should().Equal("records held", "spans held", "records sent", "spans sent");
    }

    private const string Uuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
    private const string Prefix = "0198c2a41f3b7c2d9e556a1b";
    private const string Minted = "65a1b2c3d4e5f60718293a4b";
    private const string LegacyId = "syn-1";

    /// <summary>One record write-back sent as "sent", known by <paramref name="legacyId"/> or, with none, by its own uuid.</summary>
    private sealed class OneRecord(string? legacyId, params string[] otherNames) : DecomposerBase(NullLogger.Instance)
    {
        private string? _legacyId = legacyId;

        /// <summary>Runs before the first adoption, as another writer that gets in between the plan and the write.</summary>
        public Action<OneRecord>? BeforeAdoption { get; set; }

        /// <summary>What write-back sent of the record.</summary>
        public string Sent { get; set; } = "sent";

        public void Take(string id) => _legacyId = id;

        private KeyedTable Table => new(
            (ids, _) => Task.FromResult<IReadOnlySet<string>>(ids.Where(id => id == _legacyId).ToHashSet(StringComparer.Ordinal)),
            [new WireIdResolver(
                (ids, _, _) => Task.FromResult(_legacyId is { } key
                    ? ids.Where(otherNames.Contains).Select(id => new WireLegacyId(id, key))
                    : []),
                PulledOnly: false, TakesUuids: true)],
            (ids, _, _) => Task.FromResult(_legacyId is null
                ? ids.Where(otherNames.Contains).Select(id => new UnkeyedOwnId(id, WriteBackMaySend: true, "own-source", Sent))
                : []),
            (ids, _) =>
            {
                BeforeAdoption?.Invoke(this);
                BeforeAdoption = null;
                if (_legacyId is not null || ids.FirstOrDefault(otherNames.Contains) is not { } id)
                    return Task.FromResult(Enumerable.Empty<(string, Guid?)>());
                _legacyId = id;
                return Task.FromResult<IEnumerable<(string, Guid?)>>([(id, null)]);
            },
            (_, _) => Task.FromResult(0),
            (ids, _, _) => Task.FromResult<IEnumerable<WriteBackSendable>>(
                [.. ids.Where(id => id == _legacyId).Select(id => new WriteBackSendable(id, "own-source", Sent))]));

        public async Task<List<(string? Id, PulledCopy Copy)>> PullAsync(bool sentCoerced, params Entry[] documents)
        {
            Task<Dictionary<Entry, PlannedIdentity>> PlanAsync(IEnumerable<Entry> planned) => PlanStoredIdentitiesAsync(
                planned, [Table], CancellationToken.None,
                sentCopy: (document, stored) => document.Notes == stored,
                sentUnder: sentCoerced ? MongoObjectId.Coerce : null);

            using var pull = NightscoutPull.Begin();
            var pointed = await ApplyStoredIdentitiesAsync(await PlanAsync(documents), [Table], PlanAsync, CancellationToken.None);
            return [.. documents.Select(d => (d.Id, pointed[d].Copy))];
        }
    }

    private static Entry Document(string id, string? identifier, string says) => new()
    {
        Id = id,
        UpstreamIdentifier = identifier,
        Type = "sgv",
        Mills = 1_780_000_000_000,
        Notes = says,
    };

    /// <summary>
    /// Of two copies under two names of one record, only the current one is weighed against what was sent: an old copy
    /// that differs from it is no edit, and an edit of the current one is applied although the old copy is still what was sent.
    /// </summary>
    [Theory]
    [InlineData("current by the prefix", null, Prefix, null, Uuid, null, Prefix)]
    [InlineData("current by the identifier", null, Minted, Uuid, Prefix, null, Uuid)]
    [InlineData("current by the prefix, both by identifier", null, Minted, Prefix, Minted, Uuid, Prefix)]
    [InlineData("the prefix taken before", Prefix, Prefix, null, Uuid, null, Prefix)]
    [InlineData("the uuid taken before", Uuid, Prefix, null, Uuid, null, Uuid)]
    [InlineData("a record with an uploader's id", LegacyId, Prefix, null, Uuid, null, LegacyId)]
    [InlineData("the uploader's id sent before the uuid", LegacyId, Minted, LegacyId, Minted, Uuid, LegacyId)]
    public async Task OfTwoCopiesUnderTwoNames_TheCurrentOneDecides(
        string because, string? legacyId, string currentId, string? currentIdentifier, string oldId, string? oldIdentifier, string storedUnder)
    {
        foreach (var (currentSays, oldSays, currentIs) in new[]
                 {
                     ("sent", "old", PulledCopy.Echo),
                     ("edited", "old", PulledCopy.UpstreamEdit),
                     ("edited", "sent", PulledCopy.UpstreamEdit),
                 })
        {
            foreach (var oldFirst in new[] { false, true })
            {
                var current = Document(currentId, currentIdentifier, currentSays);
                var old = Document(oldId, oldIdentifier, oldSays);

                var pulled = await new OneRecord(legacyId, Prefix, Uuid).PullAsync(sentCoerced: true, oldFirst ? [old, current] : [current, old]);

                pulled.Should().Equal(
                    oldFirst ? [(storedUnder, PulledCopy.Echo), (storedUnder, currentIs)] : [(storedUnder, currentIs), (storedUnder, PulledCopy.Echo)],
                    "{0}, {1} beside {2}", because, currentSays, oldSays);
            }
        }
    }

    /// <summary>A collection write-back sends under the whole id has its current copy there, and the prefix is the older name.</summary>
    [Fact]
    public async Task OfTwoCopies_WhereTheWholeIdIsSent_ThatOneDecides()
    {
        var pulled = await new OneRecord(null, Prefix, Uuid).PullAsync(
            sentCoerced: false, Document(Prefix, null, "old"), Document(Uuid, null, "edited"));

        pulled.Should().Equal((Uuid, PulledCopy.Echo), (Uuid, PulledCopy.UpstreamEdit));
    }

    /// <summary>
    /// The document an uploader keeps upstream under the id it gave the record is no copy write-back left, so its edit is
    /// applied although write-back would write onto its own copy.
    /// </summary>
    [Theory]
    [InlineData(LegacyId, null)]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-ffffffffffff", null)]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-ffffffffffff", "0198c2a4-1f3b-7c2d-9e55-ffffffffffff")]
    [InlineData("0198c2a41f3b7c2d9e55ffff", null)]
    public async Task TheUploadersOwnDocument_IsNoOldCopy(string legacyId, string? identifier)
    {
        var pulled = await new OneRecord(legacyId, Prefix).PullAsync(
            sentCoerced: true, Document(identifier is null ? legacyId : Minted, identifier, "edited"), Document(Minted, Prefix, "sent"));

        pulled[0].Should().Be((legacyId, PulledCopy.UpstreamEdit));
        pulled[1].Should().Be((legacyId, PulledCopy.Echo));
    }

    /// <summary>
    /// Another writer gives the record its legacy id between the plan and the write. The document is planned again onto
    /// that record: an echo stays one, and an edit made upstream is still applied under the record's own source.
    /// </summary>
    [Theory]
    [InlineData(Prefix, null, Prefix, "sent", PulledCopy.Echo)]
    [InlineData(Minted, Prefix, Prefix, "sent", PulledCopy.Echo)]
    [InlineData(Minted, Prefix, LegacyId, "sent", PulledCopy.Echo)]
    [InlineData(Prefix, null, Prefix, "edited", PulledCopy.UpstreamEdit)]
    [InlineData(Minted, Prefix, Prefix, "edited", PulledCopy.UpstreamEdit)]
    public async Task ARecordGivenItsIdAfterThePlan_IsStillTheOneTheDocumentNames(
        string id, string? identifier, string given, string says, PulledCopy copy)
    {
        var record = new OneRecord(null, Prefix) { BeforeAdoption = r => r.Take(given) };

        (await record.PullAsync(sentCoerced: true, Document(id, identifier, says))).Should().Equal((given, copy));
    }

    /// <summary>What was the echo when the pull planned it is no edit because the record was sent anew since.</summary>
    [Fact]
    public async Task AnEcho_StaysOne_WhenItsRecordIsSentAnewAfterThePlan()
    {
        var record = new OneRecord(null, Prefix)
        {
            BeforeAdoption = r =>
            {
                r.Take(Prefix);
                r.Sent = "resent";
            },
        };

        (await record.PullAsync(sentCoerced: true, Document(Minted, Prefix, "sent"))).Should().Equal((Prefix, PulledCopy.Echo));
    }

    /// <summary>A record that is gone when the pull writes leaves its document to be stored under the <c>_id</c> it came with.</summary>
    [Fact]
    public async Task ADocumentWhoseRecordIsGoneAfterThePlan_KeepsItsOwnId()
    {
        var names = new[] { Prefix };
        var record = new OneRecord(null, names) { BeforeAdoption = _ => names[0] = "gone" };

        (await record.PullAsync(sentCoerced: true, Document(Minted, Prefix, "sent"))).Should().Equal((Minted, PulledCopy.Unsent));
    }
}
