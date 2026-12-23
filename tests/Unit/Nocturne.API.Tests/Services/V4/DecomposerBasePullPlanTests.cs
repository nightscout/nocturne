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
}
