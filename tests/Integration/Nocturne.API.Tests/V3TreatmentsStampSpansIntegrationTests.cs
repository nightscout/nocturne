using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// v3 serves state spans and profile activations as treatments, so a change to only one of them
/// moves the treatments stamp a client reads before it asks for history.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class V3TreatmentsStampSpansIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task A_change_to_only_a_state_span_moves_the_treatments_stamp()
    {
        var now = DateTime.UtcNow;
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = now.AddHours(-1),
            Source = "uploader",
            LegacyId = "span-1",
        };

        await AssertMovedByAsync(span, now);
    }

    [Fact]
    public async Task A_change_to_only_a_profile_activation_moves_the_treatments_stamp()
    {
        var now = DateTime.UtcNow;
        var activation = new ProfileActivationEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = now.AddHours(-1),
            Phase = "Requested",
            Origin = "Uploader",
            BaseProfileName = "Weekend",
            LegacyId = "activation-1",
        };

        await AssertMovedByAsync(activation, now);
    }

    private async Task AssertMovedByAsync(object changed, DateTime now)
    {
        var treatmentsStamp = now.AddMinutes(-30);
        var changedStamp = now.AddMinutes(-5);
        var bolus = new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-1), Insulin = 1 };
        await WithTenantScopeAsync(async services =>
        {
            await using var context = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            context.Add(bolus);
            await context.SaveChangesAsync();
            context.Entry(bolus).Property("SysUpdatedAt").CurrentValue = treatmentsStamp;
            await context.SaveChangesAsync();
            return true;
        });
        (await ReadAsync()).Should().BeCloseTo(treatmentsStamp, TimeSpan.FromMilliseconds(1));

        await WithTenantScopeAsync(async services =>
        {
            await using var context = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            context.Add(changed);
            await context.SaveChangesAsync();
            context.Entry(changed).Property("SysUpdatedAt").CurrentValue = changedStamp;
            await context.SaveChangesAsync();
            return true;
        });

        (await ReadAsync()).Should().BeCloseTo(changedStamp, TimeSpan.FromMilliseconds(1));
    }

    private Task<DateTime?> ReadAsync() =>
        WithTenantScopeAsync(services => services.GetRequiredService<ICollectionLastModifiedReader>()
            .LastModifiedAsync(ApplicationConstants.ApiRoutes.Native.Treatments, CancellationToken.None));
}
