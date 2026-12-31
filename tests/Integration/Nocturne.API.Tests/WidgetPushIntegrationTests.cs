using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>From an uploaded reading to the push, over the services as the API registers them.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class WidgetPushIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : AppPushTokenTestBase(fixture, output)
{
    private IJobLedger Ledger => Fixture.Services.GetRequiredService<IJobLedger>();

    public override async Task DisposeAsync()
    {
        Fixture.PushSender.CanSend = false;
        Fixture.PushSender.Answering = null;
        Fixture.PushSender.Sent.Clear();
        await base.DisposeAsync();
    }

    private async Task<string> RegisterAndUploadAsync(bool canSend)
    {
        Fixture.PushSender.CanSend = canSend;
        var token = NewToken();
        var registered = await (await ConnectAppAsync(Person)).PostAsJsonAsync(Route, Body(token));
        JsonNode.Parse(await registered.Content.ReadAsStringAsync())!["canSendPushes"]!.GetValue<bool>().Should().Be(canSend);
        await UploadAsync();
        return token;
    }

    private async Task UploadAsync()
    {
        var now = DateTimeOffset.UtcNow;
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new[]
        {
            new { type = "sgv", sgv = 110, date = now.ToUnixTimeMilliseconds(), dateString = now.ToString("O"), device = "test" },
        })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task An_uploaded_reading_gives_a_push()
    {
        var token = await RegisterAndUploadAsync(canSend: true);

        await Eventually.UntilAsync("the run to be requested",
            async () => await Ledger.FindAsync(WidgetPushJob.JobName, Fixture.TenantId, default) is { NextDueAt: not null });
        var scheduler = Scheduler();
        await scheduler.PollAsync(default);
        await scheduler.DrainAsync();

        Fixture.PushSender.Sent.Select(push => (push.Kind, push.Token)).Should().Equal(("widget", token));
    }

    private JobScheduler Scheduler()
    {
        IScheduledJob[] jobs = [Fixture.Services.GetServices<IScheduledJob>().Single(job => job.Name == WidgetPushJob.JobName)];
        return ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
    }

    [Fact]
    public async Task An_upload_does_not_wait_for_a_push_that_gets_no_answer()
    {
        var answer = new TaskCompletionSource();
        Fixture.PushSender.Answering = answer.Task;
        await RegisterAndUploadAsync(canSend: true);
        await Eventually.UntilAsync("the run to be requested",
            async () => await Ledger.FindAsync(WidgetPushJob.JobName, Fixture.TenantId, default) is { NextDueAt: not null });
        var scheduler = Scheduler();
        await scheduler.PollAsync(default);
        await Eventually.UntilAsync("the push to be under way", () => !Fixture.PushSender.Sent.IsEmpty);

        // Shorter than any time that the push itself can take.
        await UploadAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Fixture.PushSender.Sent.Should().ContainSingle();
        answer.SetResult();
        await scheduler.DrainAsync();
    }

    [Fact]
    public async Task On_a_server_that_sends_none_an_uploaded_reading_asks_for_no_run()
    {
        var before = await Ledger.FindAsync(WidgetPushJob.JobName, Fixture.TenantId, default);
        await RegisterAndUploadAsync(canSend: false);

        // Requests leave in order, so once this one is in the ledger an earlier one would be too.
        var later = await AuthTestHelpers.SeedTenantAsync(Fixture, $"later-{Guid.NewGuid():N}"[..20], "Later Site");
        Fixture.Services.GetRequiredService<WidgetPushRequests>().Ask(later);
        await Eventually.UntilAsync("the later request",
            async () => await Ledger.FindAsync(WidgetPushJob.JobName, later, default) is not null);

        (await Ledger.FindAsync(WidgetPushJob.JobName, Fixture.TenantId, default)).Should().BeEquivalentTo(before);
    }
}
