using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Tests.Services.Connectors;

public class TandemRedateCommandTests
{
    private static readonly string Job = ConnectorBackgroundService<TandemConnectorConfiguration>.AuditEndpoint;

    [Fact]
    public void Only_the_verb_as_the_first_argument_invokes_the_command()
    {
        TandemRedateCommand.IsInvoked(["tandem-redate", "--tenant", "a"]).Should().BeTrue();
        TandemRedateCommand.IsInvoked([]).Should().BeFalse();
        TandemRedateCommand.IsInvoked(["--urls", "tandem-redate"]).Should().BeFalse();
    }

    [Fact]
    public void Parses_a_dry_run_with_every_option()
    {
        var (parsed, error) = TandemRedateCommand.Parse(
            ["--tenant", "rhys", "--dry-run", "--pump", "1234567", "--from", "2026-10-01", "--to", "2026-11-30"]);

        error.Should().BeNull();
        parsed.Should().Be(new TandemRedateCommand.Arguments(
            "rhys", new TandemRedateOptions("1234567", new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30), Apply: false)));
    }

    [Theory]
    [InlineData(new[] { "--apply" }, "--tenant is required.")]
    [InlineData(new[] { "--dry-run" }, "--tenant is required.")]
    [InlineData(new[] { "--tenant", "--apply" }, "--tenant needs a value.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--pump" }, "--pump needs a value.")]
    [InlineData(new[] { "--tenant", "rhys" }, "Give exactly one of --dry-run and --apply.")]
    [InlineData(new[] { "--tenant", "rhys", "--dry-run", "--apply" }, "Give exactly one of --dry-run and --apply.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--from", "01/10/2026" }, "--from needs a date as yyyy-MM-dd, not '01/10/2026'.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--from", "2026-11-02", "--to", "2026-11-01" }, "--from is after --to.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--force" }, "Unknown argument '--force'.")]
    public void Refuses_arguments_that_do_not_make_a_run(string[] args, string expected)
    {
        var (parsed, error) = TandemRedateCommand.Parse(args);

        parsed.Should().BeNull();
        error.Should().Be(expected);
    }

    [Fact]
    public void One_pump_date_may_be_both_the_first_and_the_last()
    {
        var (parsed, error) = TandemRedateCommand.Parse(
            ["--tenant", "rhys", "--apply", "--from", "2026-11-03", "--to", "2026-11-03"]);

        error.Should().BeNull();
        parsed!.Options.From.Should().Be(parsed.Options.To);
    }

    [Fact]
    public async Task An_apply_without_a_tenant_exits_before_reading_anything()
    {
        var output = new StringWriter();

        var exit = await TandemRedateCommand.RunAsync(
            new ServiceCollection().BuildServiceProvider(), ["tandem-redate", "--apply"], output, CancellationToken.None);

        exit.Should().Be(TandemRedateCommand.UsageError);
        output.ToString().Should().Contain("--tenant is required.").And.Contain(TandemRedateCommand.Usage);
    }

    [Fact]
    public async Task An_unknown_tenant_is_unresolved()
    {
        var tenants = new Mock<ITenantRepository>();
        var output = new StringWriter();

        var exit = await TandemRedateCommand.RunAsync(
            Services(tenants.Object, Mock.Of<IJobLedger>(), new FakeTimeProvider()),
            ["tandem-redate", "--tenant", "nobody", "--dry-run"], output, CancellationToken.None);

        exit.Should().Be(TandemRedateCommand.Unresolved);
        output.ToString().Should().Contain("No tenant has the slug 'nobody'.");
    }

    [Fact]
    public async Task An_apply_waits_for_a_running_sync_until_the_wait_is_over_and_then_writes_nothing()
    {
        var tenant = new TenantRecord(Guid.CreateVersion7(), "rhys", "Rhys", IsActive: true, IsDemo: false,
            AllowAccessRequests: false, AllowPublicDocs: false, null, null, null, null, null, null, null, null, null,
            null, null, DateTime.UnixEpoch, DateTime.UnixEpoch, null);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("rhys", It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.FindAsync(Job, tenant.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), Job, tenant.Id,
                null, null, null, "scheduler:1", DateTimeOffset.UtcNow.AddHours(1), 0, null));
        var time = new FakeTimeProvider();
        var start = time.GetUtcNow();
        var output = new StringWriter();

        var run = TandemRedateCommand.RunAsync(
            Services(tenants.Object, ledger.Object, time),
            ["tandem-redate", "--tenant", "rhys", "--apply"], output, CancellationToken.None);
        output.ToString().Should().Contain("A Tandem sync is running for this tenant.");
        time.Advance(TimeSpan.FromMinutes(10));
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(30));

        exit.Should().Be(TandemRedateCommand.SyncHeld);
        output.ToString().Should().Contain("held its lease for 10 minutes. Nothing was written.");
        ledger.Verify(l => l.TryHoldAsync(
            It.IsAny<string>(), Job, tenant.Id, start.AddMinutes(5), It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.TryHoldAsync(
            It.IsAny<string>(), Job, tenant.Id, start.AddMinutes(15), It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.TryHoldAsync(
            It.IsAny<string>(), Job, tenant.Id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        ledger.Verify(l => l.ReleaseAsync(It.IsAny<JobLease>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ServiceProvider Services(ITenantRepository tenants, IJobLedger ledger, TimeProvider time) =>
        new ServiceCollection()
            .AddSingleton(tenants)
            .AddSingleton(ledger)
            .AddSingleton(time)
            .BuildServiceProvider();
}
