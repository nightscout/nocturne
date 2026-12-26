using System.Globalization;
using System.Linq.Expressions;
using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using static Nocturne.API.Tests.Migration.MigrationJobHarness;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A page is stored <see cref="MigrationJob.StorePartSize"/> documents at a time. Documents that Nocturne could not
/// store give their collection a cause, so the import does not read as whole, and importing again stores them.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationPartStorageTests
{
    private const int Part = MigrationJob.StorePartSize;

    private static readonly DateTimeOffset Start = new(2026, 2, 2, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A document <paramref name="n"/> minutes older than <see cref="Start"/>, with a dose that cannot be read.</summary>
    private static string Document(int n)
    {
        var at = Start.AddMinutes(-n);
        return $$"""{"_id":"e{{n}}","type":"sgv","sgv":120,"date":{{at.ToUnixTimeMilliseconds()}},"created_at":"{{at.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}}","eventType":"Correction Bolus","insulin":"a lot"}""";
    }

    /// <summary>A Nightscout with <paramref name="count"/> documents in every dated collection, which honours the date filter.</summary>
    private static HttpMessageHandler Source(int count) => new RoutedNightscoutWithQuery(uri =>
    {
        if (uri.AbsolutePath is not ("/api/v1/entries.json" or "/api/v1/treatments.json"))
            return Json(HttpStatusCode.NotFound);

        var query = Uri.UnescapeDataString(uri.Query);
        var upper = Value("[$lte]=");
        var to = long.TryParse(upper, out var mills)
            ? DateTimeOffset.FromUnixTimeMilliseconds(mills)
            : DateTimeOffset.Parse(upper!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var served = Enumerable.Range(1, count).Where(n => Start.AddMinutes(-n) <= to)
            .Take(int.Parse(Value("count=")!, CultureInfo.InvariantCulture));
        return Json(HttpStatusCode.OK, "[" + string.Join(',', served.Select(Document)) + "]");

        string? Value(string marker) =>
            query.IndexOf(marker, StringComparison.Ordinal) is >= 0 and var at ? query[(at + marker.Length)..].Split('&')[0] : null;
    });

    private static DecompositionResult Storing(IEnumerable<object> documents)
    {
        var result = new DecompositionResult();
        result.CreatedRecords.AddRange(documents);
        return result;
    }

    [Fact]
    public async Task A_full_page_is_stored_in_parts_and_counted_whole()
    {
        var parts = new List<string[]>();
        await using var provider = BuildProvider(Source(LegacyReadLimits.MaxMergedCount + 25), entryOutcome: part =>
        {
            parts.Add([.. part.Select(e => e.Id!)]);
            return Storing(part);
        });

        var status = await RunAsync(provider, null, ["entries"], time: new FakeTimeProvider(Start));

        parts.Should().OnlyContain(p => p.Length <= Part);
        parts[0].Should().Contain($"e{LegacyReadLimits.MaxMergedCount}", "a temp basal needs the older switch stored before it");
        parts[LegacyReadLimits.MaxMergedCount / Part - 1].Should().Contain("e1");
        parts.SelectMany(p => p).Distinct().Should().HaveCount(LegacyReadLimits.MaxMergedCount + 25);
        var entries = status.CollectionProgress["entries"];
        entries.DocumentsMigrated.Should().Be(LegacyReadLimits.MaxMergedCount + 25);
        entries.RecordsStored.Should().Be(parts.Sum(p => p.Length));
        entries.DocumentsFailed.Should().Be(0);
        entries.FailureCause.Should().BeNull();
        status.HasUnimportedCollections.Should().BeFalse();
    }

    [Fact]
    public async Task A_part_that_cannot_be_stored_costs_no_other_and_gives_the_collection_a_cause()
    {
        const int total = LegacyReadLimits.MaxMergedCount + 25;
        var stored = new HashSet<string>();
        var failing = true;
        await using var provider = BuildProvider(Source(total), entryOutcome: part =>
        {
            if (failing && part.Any(e => e.Id == $"e{Part + 1}"))
                throw new OutOfMemoryException();

            stored.UnionWith(part.Select(e => e.Id!));
            var result = Storing(part.Skip(2));
            (result.RefusedAlone, result.SkippedUnsupported) = (1, 1);
            return result;
        });
        var tenant = NewTenant();

        var status = await RunAsync(provider, null, ["entries"], owner: tenant, time: new FakeTimeProvider(Start));

        status.State.Should().Be(MigrationJobState.Completed);
        status.HasFailures.Should().BeTrue();
        status.HasUnimportedCollections.Should().BeTrue();
        stored.Should().HaveCount(total - Part, "the parts and the page after the failed one are stored");
        var entries = status.CollectionProgress["entries"];
        entries.IsComplete.Should().BeTrue();
        entries.FailureCause.Should().Be(MigrationFailureCause.Internal);
        var storedParts = LegacyReadLimits.MaxMergedCount / Part;
        entries.DocumentsFailed.Should().Be(Part + storedParts, "the failed part, and one document refused in each of the others");
        entries.DocumentsSkippedUnsupported.Should().Be(storedParts);
        entries.DocumentsMigrated.Should().Be(total - Part - 2 * storedParts);

        failing = false;
        var again = await RunAsync(provider, null, ["entries"], owner: tenant, time: new FakeTimeProvider(Start));

        stored.Should().HaveCount(total);
        again.CollectionProgress["entries"].FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task Doses_not_taken_are_counted_in_the_parts_that_were_stored()
    {
        await using var provider = BuildProvider(Source(2 * Part + 5), treatmentOutcome: part =>
            part.Any(t => t.Id == "e1") ? throw new OutOfMemoryException() : Storing(part));

        var status = await RunAsync(provider, null, ["treatments"], time: new FakeTimeProvider(Start));

        var treatments = status.CollectionProgress["treatments"];
        treatments.DocumentsFailed.Should().Be(Part);
        treatments.DosesNotTaken.Should().Be(Part + 5);
    }

    /// <summary>With some recent data in, a person can use the app while the older history is read.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Recent_data_is_ready_unless_none_of_it_was_stored(bool losesAll, bool expected)
    {
        const int recent = 14 * 24 * 60;
        var ready = new List<bool>();
        MigrationJob? running = null;
        await using var provider = BuildProvider(Source(30 * 24 * 60), entryOutcome: part =>
        {
            var newest = int.Parse(part[0].Id![1..], CultureInfo.InvariantCulture);
            if (newest > recent + 1)
                ready.Add(running!.GetStatus().RecentDataReady);
            return newest == 1 || (losesAll && newest <= recent + 1) ? throw new OutOfMemoryException() : Storing(part);
        });

        var status = await RunAsync(
            provider, job => running = job, ["entries"], time: new FakeTimeProvider(Start), readFirst: TimeSpan.FromDays(14));

        ready.Should().NotBeEmpty("the older part of the range is read too").And.OnlyContain(r => r == expected);
        status.CollectionProgress["entries"].FailureCause.Should().Be(MigrationFailureCause.Internal);
    }

    /// <summary>
    /// The page the host stopped in is read again from its start, so neither the counts nor the failure of its first
    /// go may stay.
    /// </summary>
    [Fact]
    public async Task A_page_the_host_stopped_between_two_parts_is_counted_once()
    {
        const int total = 3 * Part;
        using var stop = new CancellationTokenSource();
        var calls = 0;
        await using var provider = BuildProvider(Source(total), treatmentOutcome: part =>
        {
            switch (++calls)
            {
                case 1:
                    throw new OutOfMemoryException();
                case 2:
                    stop.Cancel();
                    break;
            }

            return Storing(part);
        });
        var service = CreateService(provider, time: new FakeTimeProvider(Start));
        var tenant = NewTenant();
        var job = await service.StartMigrationAsync(
            new StartMigrationRequest
            {
                Mode = MigrationMode.Api,
                NightscoutUrl = "https://example-nightscout.invalid",
                Collections = ["treatments"],
            },
            tenant, starter: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSliceAsync(tenant, stop.Token));
        calls.Should().Be(2, "a stopped page stores no further part");
        await RunToEndAsync(service, tenant);

        var treatments = (await service.GetStatusAsync(tenant.TenantId, job.Id)).CollectionProgress["treatments"];
        treatments.DocumentsMigrated.Should().Be(total);
        treatments.DosesNotTaken.Should().Be(total);
        treatments.DocumentsFailed.Should().Be(0);
        treatments.FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_part_is_still_reported_when_a_later_slice_ends_the_run()
    {
        await using var provider = BuildProvider(Source(LegacyReadLimits.MaxMergedCount + 25), entryOutcome: part =>
            part[0].Id == "e1" ? throw new OutOfMemoryException() : Storing(part));
        var service = new MigrationJobService(
            NullLogger<MigrationJobService>.Instance,
            provider,
            new ConfigurationBuilder().Build(),
            provider.GetRequiredService<INocturneDbContextFactory>(),
            new MarkingSecrets(),
            new FakeTimeProvider(Start))
        {
            SliceLength = TimeSpan.Zero,
        };
        var tenant = NewTenant();
        var job = await service.StartMigrationAsync(
            new StartMigrationRequest
            {
                Mode = MigrationMode.Api,
                NightscoutUrl = "https://example-nightscout.invalid",
                Collections = ["entries"],
            },
            tenant, starter: null);

        await RunToEndAsync(service, tenant);

        var status = await service.GetStatusAsync(tenant.TenantId, job.Id);
        status.State.Should().Be(MigrationJobState.Completed);
        status.HasUnimportedCollections.Should().BeTrue();
        status.CollectionProgress["entries"].FailureCause.Should().Be(MigrationFailureCause.Internal);
    }

    public static TheoryData<Exception, MigrationFailureCause?> ProfileFailures => new()
    {
        { new OutOfMemoryException(), MigrationFailureCause.Internal },
        { new DbUpdateException("the store did not answer"), MigrationFailureCause.Internal },
        { new InputRefusedException("a text is too long"), null },
        { new DbUpdateException("refused", new PostgresException("too long", "ERROR", "ERROR", "22001")), null },
    };

    /// <summary>A profile refused for what it holds is refused by the next import too, so the person is not told to import again.</summary>
    [Theory]
    [MemberData(nameof(ProfileFailures))]
    public async Task A_profile_that_cannot_be_stored_gives_a_cause_unless_it_was_refused(
        Exception failure, MigrationFailureCause? cause)
    {
        await using var provider = BuildProvider(
            Serving("/api/v1/profile.json", """[{"_id":"a","defaultProfile":"Default"},{"_id":"b","defaultProfile":"Default"}]"""),
            profileOutcome: profile => profile.Id == "a" ? throw failure : new());

        var status = await RunAsync(provider, "profile");

        var profile = status.CollectionProgress["profile"];
        (profile.DocumentsMigrated, profile.DocumentsFailed).Should().Be((1, 1));
        profile.FailureCause.Should().Be(cause);
    }

    /// <summary>A step that pages on no time is read again from its start, so what failed there before is dealt with again.</summary>
    [Fact]
    public async Task A_profile_stored_when_the_step_is_read_again_leaves_no_cause()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        await using var provider = BuildProvider(
            Serving("/api/v1/profile.json", """[{"_id":"a","defaultProfile":"Default"},{"_id":"b","defaultProfile":"Default"}]"""),
            profileOutcome: _ =>
            {
                if (++calls != 1)
                    return new();

                stop.Cancel();
                throw new OutOfMemoryException();
            });
        var service = CreateService(provider, time: new FakeTimeProvider(Start));
        var tenant = NewTenant();
        var job = await service.StartMigrationAsync(
            new StartMigrationRequest
            {
                Mode = MigrationMode.Api,
                NightscoutUrl = "https://example-nightscout.invalid",
                Collections = ["profile"],
            },
            tenant, starter: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSliceAsync(tenant, stop.Token));
        (await service.GetStatusAsync(tenant.TenantId, job.Id)).CollectionProgress["profile"].FailureCause
            .Should().Be(MigrationFailureCause.Internal);
        await RunToEndAsync(service, tenant);

        var status = await service.GetStatusAsync(tenant.TenantId, job.Id);
        status.HasUnimportedCollections.Should().BeFalse();
        status.CollectionProgress["profile"].FailureCause.Should().BeNull();
        status.CollectionProgress["profile"].DocumentsMigrated.Should().Be(2);
    }

    /// <summary>Runs <paramref name="saving"/> before each save that adds an imported token, with the token's label.</summary>
    private sealed class TokenSaves(Action<string> saving) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var grant in eventData.Context!.ChangeTracker.Entries<OAuthGrantEntity>().Where(e => e.State == EntityState.Added))
                saving(grant.Entity.Label!);
            return ValueTask.FromResult(result);
        }
    }

    private static HttpMessageHandler Tokens() => Serving(new Dictionary<string, string>
    {
        ["/api/v2/authorization/roles"] = """[{"name":"readable","permissions":["*:*:read"]}]""",
        ["/api/v2/authorization/subjects"] =
            """[{"_id":"a","name":"Phone","roles":["readable"],"accessToken":"phone-0000000000000001"},{"_id":"b","name":"Pump","roles":["readable"],"accessToken":"pump-0000000000000002"}]""",
    });

    /// <summary>A device whose token was not stored cannot sign in, and only a new import stores it.</summary>
    [Theory]
    [MemberData(nameof(ProfileFailures))]
    public async Task An_access_token_that_cannot_be_stored_gives_a_cause_unless_it_was_refused(
        Exception failure, MigrationFailureCause? cause)
    {
        await using var provider = BuildProvider(
            Tokens(), interceptor: new TokenSaves(label => { if (label == "Phone") throw failure; }));

        var status = await RunAsync(provider, "subjects");

        var subjects = status.CollectionProgress["subjects"];
        (subjects.DocumentsMigrated, subjects.DocumentsFailed).Should().Be((1, 1));
        subjects.IsComplete.Should().BeTrue();
        subjects.FailureCause.Should().Be(cause);
        status.HasUnimportedCollections.Should().Be(cause is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_access_token_stored_when_the_step_is_read_again_leaves_no_cause(bool stopsInTheLastSave)
    {
        using var stop = new CancellationTokenSource();
        var saves = 0;
        await using var provider = BuildProvider(Tokens(), interceptor: new TokenSaves(_ =>
        {
            switch (++saves)
            {
                case 1 when !stopsInTheLastSave:
                    stop.Cancel();
                    throw new OutOfMemoryException();
                case 1:
                    throw new OutOfMemoryException();
                case 2 when stopsInTheLastSave:
                    stop.Cancel();
                    throw new OperationCanceledException(stop.Token);
            }
        }));
        var service = CreateService(provider, time: new FakeTimeProvider(Start));
        var tenant = NewTenant();
        var job = await service.StartMigrationAsync(
            new StartMigrationRequest
            {
                Mode = MigrationMode.Api,
                NightscoutUrl = "https://example-nightscout.invalid",
                Collections = ["subjects"],
            },
            tenant, starter: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSliceAsync(tenant, stop.Token));
        var stopped = (await service.GetStatusAsync(tenant.TenantId, job.Id)).CollectionProgress["subjects"];
        stopped.FailureCause.Should().Be(MigrationFailureCause.Internal);
        stopped.IsComplete.Should().BeFalse("the host stopped before the last token was stored");
        await RunToEndAsync(service, tenant);

        var status = await service.GetStatusAsync(tenant.TenantId, job.Id);
        status.HasUnimportedCollections.Should().BeFalse();
        status.CollectionProgress["subjects"].FailureCause.Should().BeNull();
        status.CollectionProgress["subjects"].DocumentsMigrated.Should().Be(2);
    }

    /// <summary>Fails each read of the stored foods.</summary>
    private sealed class FailingFoodReads : IQueryExpressionInterceptor
    {
        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
            ExpressionPrinter.Print(queryExpression).Contains(nameof(FoodEntity), StringComparison.Ordinal)
                ? throw new InvalidOperationException("the store did not answer")
                : queryExpression;
    }

    [Fact]
    public async Task A_food_that_could_not_be_looked_up_gives_a_cause()
    {
        await using var provider = BuildProvider(
            Serving("/api/v1/food.json", """[{"_id":"a","name":"Oats","type":"food"}]"""),
            interceptor: new FailingFoodReads(),
            // The interceptor sees a query only when it is compiled, and other tests compile the same one.
            database: o => o.UseInMemoryDatabase("failing-food-reads").EnableServiceProviderCaching(false));

        var status = await RunAsync(provider, "food");

        var food = status.CollectionProgress["food"];
        (food.DocumentsMigrated, food.DocumentsFailed).Should().Be((0, 1));
        food.FailureCause.Should().Be(MigrationFailureCause.Internal);
    }
}
