using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Both pump-mode folds against Postgres, with data that arrives late: a suspend dated inside a suspension that
/// already ended opens no suspension over it, a late suspension ends no later than the first suspension after it
/// however many spans lie between, and a resume dated inside a suspension cuts it only when a record ended it.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class PumpModeFoldLateDataIntegrationTests : ApiIntegrationTestBase
{
    private const string Suspended = nameof(PumpModeState.Suspended);

    private readonly DateTime _t0 = AtMillisecond(DateTime.UtcNow.AddDays(-3));

    public PumpModeFoldLateDataIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private DateTime At(int minutes) => _t0.AddMinutes(minutes);

    [Fact]
    public async Task A_late_suspend_inside_a_suspension_its_resume_ended_opens_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreTreatmentsAsync(tenant, PumpEvent("suspend", "Pump Suspend", At(0)));
        await StoreTreatmentsAsync(tenant, PumpEvent("resume", "Pump Resume", At(120)));

        await StoreTreatmentsAsync(tenant, PumpEvent("suspend-late", "Pump Suspend", At(60)));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(0), (DateTime?)At(120))]);
    }

    [Fact]
    public async Task A_late_suspended_status_inside_a_suspension_another_writer_ended_opens_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: false));
        await StoreSpanAsync(tenant, "other-suspension", At(0), At(60));

        await StoreStatusesAsync(tenant, Status("suspend-late", At(30), suspended: true));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(0), (DateTime?)At(60))]);
    }

    [Fact]
    public async Task A_late_suspended_status_inside_a_suspension_another_writer_ended_before_the_next_status_opens_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(0), suspended: false));
        await StoreStatusesAsync(tenant, Status("delivering", At(30), suspended: false));
        await StoreSpanAsync(tenant, "other-suspension", At(10), At(20));

        await StoreStatusesAsync(tenant, Status("suspend-late", At(15), suspended: true));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(10), (DateTime?)At(20))]);
    }

    [Fact]
    public async Task A_late_suspend_inside_a_suspension_its_resume_ended_runs_from_its_end_to_its_own_resume()
    {
        var tenant = await NewTenantAsync();
        await StoreTreatmentsAsync(tenant, PumpEvent("suspend", "Pump Suspend", At(0)));
        await StoreTreatmentsAsync(tenant, PumpEvent("resume", "Pump Resume", At(10)));

        await StoreTreatmentsAsync(
            tenant, PumpEvent("suspend-late", "Pump Suspend", At(5)), PumpEvent("resume-late", "Pump Resume", At(15)));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(0), (DateTime?)At(10)), (At(10), (DateTime?)At(15))]);
    }

    /// <summary>
    /// A late resume inside a suspension a resume ended, after a suspend repeated during it that opened nothing, cuts
    /// it: the resume that ended it is read past the repeated suspend, which opens the rest of the cut.
    /// </summary>
    [Fact]
    public async Task A_late_resume_inside_a_suspension_a_resume_ended_past_a_repeated_suspend_cuts_it_and_opens_that_suspend()
    {
        var tenant = await NewTenantAsync();
        await StoreTreatmentsAsync(tenant, PumpEvent("suspend", "Pump Suspend", At(0)));
        await StoreTreatmentsAsync(tenant, PumpEvent("resume", "Pump Resume", At(60)));
        await StoreTreatmentsAsync(tenant, PumpEvent("suspend-again", "Pump Suspend", At(50)));

        await StoreTreatmentsAsync(tenant, PumpEvent("resume-late", "Pump Resume", At(40)));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(0), (DateTime?)At(40)), (At(50), (DateTime?)At(60))]);
    }

    /// <summary>
    /// A late resume that cuts a suspension covering a suspend whose span a person deleted leaves that span deleted
    /// and opens no other for it. The save is answered as the same one a day later, where no span was deleted.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_resume_past_a_suspend_whose_span_was_deleted_is_answered_as_saved(bool post)
    {
        const int day = 24 * 60;
        var key = $"pump-suspended-tx:{(await SendAsync("Pump Suspend", At(50), post: true)).Id}";
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{key}")).EnsureSuccessStatusCode();
        await SendAsync("Pump Suspend", At(0), post: true);
        await SendAsync("Pump Resume", At(60), post: true);
        await SendAsync("Pump Suspend", At(day), post: true);
        await SendAsync("Pump Resume", At(day + 60), post: true);
        await SendAsync("Pump Suspend", At(day + 50), post: true);

        var late = await SendAsync("Pump Resume", At(40), post);
        var withNoneDeleted = await SendAsync("Pump Resume", At(day + 40), post);

        Saved(late.Answer, At(40)).Should().Be(Saved(withNoneDeleted.Answer, At(day + 40)));
        (await SuspensionsAsync(Fixture.TenantId)).Should().Equal(
            [(At(0), (DateTime?)At(40)), (At(day), (DateTime?)At(day + 40)), (At(day + 50), (DateTime?)At(day + 60))]);
        await using var conn = await OpenPostgresAsync();
        (await conn.QueryAsync(
            "SELECT deleted_at IS NOT NULL, deleted_by_user FROM state_spans WHERE tenant_id = @tenant AND original_id = @key",
            r => (Deleted: r.GetBoolean(0), ByUser: r.GetBoolean(1)),
            ("tenant", Fixture.TenantId), ("key", key))).Should().Equal([(true, true)]);
    }

    /// <summary>
    /// The one treatment <paramref name="answer"/> holds, dated <paramref name="at"/>, less its ids and times.
    /// </summary>
    private static string Saved(string answer, DateTime at)
    {
        var parsed = JsonNode.Parse(answer)!;
        var treatment = (parsed is JsonArray saved ? saved.Should().ContainSingle().Subject! : parsed).AsObject();
        treatment["created_at"]!.GetValue<string>().Should().Be(Iso(at));
        foreach (var name in (string[])["_id", "identifier", "srvModified", "srvCreated", "mills", "created_at", "date"])
            treatment.Remove(name).Should().BeTrue(answer);
        return treatment.ToJsonString();
    }

    /// <summary>Saves a pump event through the v1 API.</summary>
    private async Task<(string Id, string Answer)> SendAsync(string eventType, DateTime at, bool post)
    {
        var id = Guid.NewGuid().ToString("N")[..24];
        var treatment = new { _id = id, eventType, created_at = Iso(at), enteredBy = "AndroidAPS" };
        var response = post
            ? await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { treatment })
            : await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", treatment);
        var answer = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(answer);
        return (id, answer);
    }

    /// <summary>
    /// A suspended status sent before the status that opened a suspension, whose pump clock dates it inside that
    /// suspension after its resume, opens no suspension over the newer one.
    /// </summary>
    [Fact]
    public async Task An_older_suspended_status_inside_a_newer_suspension_that_ended_opens_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: false));
        await StoreStatusesAsync(tenant, Status("suspend", At(60), suspended: true));
        await StoreStatusesAsync(tenant, Status("resume", At(120), suspended: false));

        await StoreStatusesAsync(tenant, Status("suspend-late", At(90), suspended: true, sent: At(30)));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(60), (DateTime?)At(120))]);
    }

    /// <summary>
    /// A suspend arrives late, with more spans of other pump modes after it than a fold reads past its time, then a
    /// suspension ended by hand or by another writer, then the stored resume. The late suspension ends where that
    /// suspension starts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_suspend_ends_where_an_ended_suspension_past_many_spans_starts(bool byHand)
    {
        var tenant = await NewTenantAsync();
        await StoreManySpansAndAnEndedSuspensionAsync(tenant, byHand);
        await StoreTreatmentsAsync(tenant, PumpEvent("resume", "Pump Resume", At(180)));

        await StoreTreatmentsAsync(tenant, PumpEvent("suspend", "Pump Suspend", At(0)));

        (await SuspensionsAsync(tenant)).Should().Equal(
            [(At(0), (DateTime?)At(150)), (At(150), (DateTime?)At(160))]);
    }

    /// <summary>
    /// The same, for a suspended status that arrives late before a stored delivering status.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_suspended_status_ends_where_an_ended_suspension_past_many_spans_starts(bool byHand)
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: false));
        await StoreStatusesAsync(tenant, Status("delivering", At(180), suspended: false));
        await StoreManySpansAndAnEndedSuspensionAsync(tenant, byHand);

        await StoreStatusesAsync(tenant, Status("suspend-late", At(0), suspended: true));

        (await SuspensionsAsync(tenant)).Should().Equal(
            [(At(0), (DateTime?)At(150)), (At(150), (DateTime?)At(160))]);
    }

    [Fact]
    public async Task A_late_resumed_status_inside_a_suspension_ended_by_hand_keeps_that_end()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: false));
        await StoreStatusesAsync(tenant, Status("suspend", At(0), suspended: true));
        await StoreStatusesAsync(tenant, Status("still", At(15), suspended: true));
        await EndByHandAsync(tenant, At(0), At(120));

        await StoreStatusesAsync(tenant, Status("resume-late", At(60), suspended: false));

        (await SuspensionsAsync(tenant)).Should().Equal([(At(0), (DateTime?)At(120))]);
    }

    /// <summary>
    /// A late resumed status inside a suspension a later status resumed, past a status still suspended, cuts it:
    /// the status that resumed it is read, so its end is a record's.
    /// </summary>
    [Fact]
    public async Task A_late_resumed_status_inside_a_suspension_a_status_resumed_cuts_it()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: false));
        await StoreStatusesAsync(tenant, Status("suspend", At(0), suspended: true));
        await StoreStatusesAsync(tenant, Status("still", At(15), suspended: true));
        await StoreStatusesAsync(tenant, Status("resume", At(30), suspended: false));

        await StoreStatusesAsync(tenant, Status("resume-late", At(12), suspended: false));

        (await SuspensionsAsync(tenant)).Should().Equal(
            [(At(0), (DateTime?)At(12)), (At(15), (DateTime?)At(30))]);
    }

    /// <summary>
    /// Two late delivering statuses inside a suspension a status resumed cut it at the first: the read of the status
    /// that resumed it leaves out the late statuses themselves.
    /// </summary>
    [Fact]
    public async Task Two_late_delivering_statuses_inside_a_suspension_a_status_resumed_cut_it_at_the_first()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: false));
        await StoreStatusesAsync(tenant, Status("suspend", At(0), suspended: true));
        await StoreStatusesAsync(tenant, Status("still-5", At(5), suspended: true));
        await StoreStatusesAsync(tenant, Status("still-10", At(10), suspended: true));
        await StoreStatusesAsync(tenant, Status("still-20", At(20), suspended: true));
        await StoreStatusesAsync(tenant, Status("still-25", At(25), suspended: true));
        await StoreStatusesAsync(tenant, Status("resume", At(30), suspended: false));

        await StoreStatusesAsync(
            tenant, Status("resume-late", At(12), suspended: false), Status("resume-late-again", At(15), suspended: false));

        (await SuspensionsAsync(tenant)).Should().Equal(
            [(At(0), (DateTime?)At(12)), (At(20), (DateTime?)At(30))]);
    }

    /// <summary>
    /// Twelve spans of other pump modes from 5 to 125 minutes, then a suspension from 150 to 160 minutes that a
    /// person ended, or another writer stored ended.
    /// </summary>
    private async Task StoreManySpansAndAnEndedSuspensionAsync(TenantContext tenant, bool byHand)
    {
        for (var i = 0; i < 12; i++)
        {
            await StoreSpanAsync(
                tenant, $"mode-{i}", At(5 + (10 * i)), At(15 + (10 * i)),
                (i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual).ToString());
        }

        await StoreSpanAsync(tenant, "other-suspension", At(150), byHand ? null : At(160));
        if (byHand)
            await EndByHandAsync(tenant, At(150), At(160));
    }

    private static DateTime AtMillisecond(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static DeviceStatus Status(string id, DateTime clock, bool suspended, DateTime? sent = null)
    {
        var at = sent ?? clock;
        return new DeviceStatus
        {
            Id = (id + Guid.NewGuid().ToString("N"))[..24],
            CreatedAt = Iso(at),
            Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            Device = "openaps://AndroidAPS",
            Pump = new PumpStatus
            {
                Clock = Iso(clock),
                Status = new PumpStatusDetails { Suspended = suspended, Status = suspended ? "suspended" : "normal" },
            },
        };
    }

    private static Treatment PumpEvent(string id, string eventType, DateTime at) => new()
    {
        Id = id + Guid.NewGuid().ToString("N")[..12],
        EventType = eventType,
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        EnteredBy = "AndroidAPS",
    };

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "late-fold-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Late fold");
        return new TenantContext(id, slug, "Late fold", true, false);
    }

    private async Task StoreStatusesAsync(TenantContext tenant, params DeviceStatus[] statuses)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(statuses);
    }

    private async Task StoreTreatmentsAsync(TenantContext tenant, params Treatment[] treatments)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
    }

    /// <summary>Stores a pump-mode span another writer wrote.</summary>
    private async Task StoreSpanAsync(
        TenantContext tenant, string id, DateTime start, DateTime? end, string state = Suspended)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:other-writer");
        await scope.ServiceProvider.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = state,
            StartTimestamp = start,
            EndTimestamp = end,
            Source = "other",
            OriginalId = id,
        }, WriteOrigin.Live);
    }

    /// <summary>Sets the end of the suspension starting at <paramref name="start"/> as a person does, by its id.</summary>
    private async Task EndByHandAsync(TenantContext tenant, DateTime start, DateTime end)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:person");
        var spans = scope.ServiceProvider.GetRequiredService<IStateSpanRepository>();
        var span = (await spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.State == Suspended && s.StartTimestamp == start);
        span.EndTimestamp = end;
        (await spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
    }

    private Task<List<(DateTime Start, DateTime? End)>> SuspensionsAsync(TenantContext tenant) => SuspensionsAsync(tenant.TenantId);

    private async Task<List<(DateTime Start, DateTime? End)>> SuspensionsAsync(Guid tenantId)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT start_timestamp, end_timestamp FROM state_spans
            WHERE tenant_id = @tenant AND deleted_at IS NULL AND NOT is_duplicate AND category = 'PumpMode' AND state = @state
            ORDER BY start_timestamp, id
            """,
            r => (r.GetDateTime(0), r.IsDBNull(1) ? (DateTime?)null : r.GetDateTime(1)),
            ("tenant", tenantId), ("state", Suspended));
    }
}
