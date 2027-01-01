using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>When a sync gives the foods of deleted carbs to the ones it reads again, and when it says that no more come.</summary>
public class GlookoReturnedFoodsTests
{
    private static GlookoAccount Account(GlookoReadState state, bool fails = false)
    {
        var account = new GlookoAccount
        {
            LatestStored = GlookoAccount.Now,
            FoodReturnFails = fails,
            FoodStatus = ConnectorFoodEntryStatus.Pending,
            History = { GlookoAccount.From("Etc/UTC", DateTime.MinValue) },
            Answers =
            {
                ["/api/v2/foods"] = $$"""{"foods":[{"guid":"f1","timestamp":"2026-07-20T08:00:00.000Z","name":"Toast","carbs":30}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"{{GlookoAccount.LastGuid}}"}""",
                [GlookoAccount.Histories] = """
                    {"histories":[{"type":"meals","guid":"m","item":{"guid":"m","timestamp":"2026-07-20T08:00:00.000Z","carbs":30,
                      "foods":[{"guid":"f1","name":"Toast","carbs":30}]}}]}
                    """,
            },
        };
        account.State.Vendor[ConnectorVendorStateKeys.ReadMode] = state.ToJson();
        account.Config.GoOnReading(state);
        return account;
    }

    [Theory]
    [InlineData(GlookoReadMode.V2)]
    [InlineData(GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.Ssv2)]
    public async Task Foods_are_returned_before_new_ones_are_matched_and_the_rest_at_the_end(GlookoReadMode mode)
    {
        var account = Account(new GlookoReadState(mode, Importing: true));
        var returnsBeforeALink = 0;
        account.Linker.Setup(linker => linker.LinkAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => returnsBeforeALink = account.FoodReturns.Count)
            .ReturnsAsync(AcceptMatchOutcome.Linked);

        (await account.SyncAsync(new SyncRequest())).Success.Should().BeTrue();

        returnsBeforeALink.Should().BePositive();
        account.FoodReturns.SkipLast(1).Should().NotBeEmpty().And.OnlyContain(complete => !complete);
        account.FoodReturns[^1].Should().BeTrue();

        account.FoodReturns.Clear();
        account.Config.GoOnReading(GlookoReadState.Read(account.State.Vendor[ConnectorVendorStateKeys.ReadMode])!);
        account.Config.ReadState.Should().BeEquivalentTo(new { Importing = false, FoodsReturned = true });
        await account.SyncAsync(new SyncRequest());
        account.FoodReturns.Should().BeEmpty("a person can have changed the foods since");
    }

    /// <summary>A change from before foods were returned left some on deleted carbs.</summary>
    [Fact]
    public async Task A_change_that_ended_before_gets_its_foods_returned_once()
    {
        var account = Account(new GlookoReadState(GlookoReadMode.Ssv2));

        await account.SyncAsync(new SyncRequest());

        account.FoodReturns.Should().Equal(true);
    }

    /// <summary>A match made now would take the place of the food that is not returned yet.</summary>
    [Theory]
    [InlineData(GlookoReadMode.V2)]
    [InlineData(GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.Ssv2)]
    public async Task A_return_that_fails_matches_no_food_and_is_tried_again(GlookoReadMode mode)
    {
        var account = Account(new GlookoReadState(mode, Importing: true), fails: true);

        (await account.SyncAsync(new SyncRequest())).Success.Should().BeFalse();

        account.Linker.VerifyNoOtherCalls();
        account.FoodReturns.Should().NotBeEmpty().And.OnlyContain(complete => !complete);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("CarbIntake", true, false)]
    [InlineData("BGCheck", true, true)]
    [InlineData("BGCheck", false, false)]
    public async Task Carbs_can_still_come_back_while_the_delete_of_them_is_stopped_or_they_are_off(
        string? stoppedKind, bool carbsOn, bool released)
    {
        var account = Account(new GlookoReadState(
            GlookoReadMode.V2, Importing: true, DeleteStopped: true, StoppedKinds: stoppedKind is null ? null : [stoppedKind]));
        account.Config.SyncCarbIntake = carbsOn;

        (await account.SyncAsync(new SyncRequest())).Success.Should().BeTrue();

        account.FoodReturns.Contains(true).Should().Be(released);
    }
}
