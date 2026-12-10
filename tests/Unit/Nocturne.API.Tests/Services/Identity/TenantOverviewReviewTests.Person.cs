using FluentAssertions;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Xunit;
using static Nocturne.API.Tests.Services.Identity.TenantOverviewTestKit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>The review read of one person, for the panel beside the list.</summary>
public partial class TenantOverviewReviewTests
{
    [Fact]
    public async Task A_person_review_holds_only_that_person_as_the_review_of_everyone_states_them()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var asked = SeedMembership(options, subjectId, "asked", ReportReader);
        var other = SeedMembership(options, subjectId, "other", ReportReader);
        var harness = new Harness(options);
        harness.Series[asked] = Harness.Period(current: 3, previous: 1);
        harness.Series[other] = Harness.Period(current: 1, previous: 3);

        var one = await harness.Service.GetPersonReviewAsync(
            subjectId, asked, FullTokenScopes, AuthType.SessionCookie, days: 14);

        harness.Reads.Select(r => r.Tenant).Should().OnlyContain(t => t == asked).And.NotBeEmpty();
        var everyone = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);
        one!.People.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(everyone.People.Single(p => p.TenantId == asked));
        one.From.Should().Be(Now.AddDays(-14));
        one.Thresholds.Should().Be(everyone.Thresholds);
    }

    [Fact]
    public async Task A_person_review_of_a_stranger_or_for_no_subject_is_not_found_and_nothing_is_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "mine", ReportReader);
        var strangers = SeedMembership(options, Guid.NewGuid(), "strangers", ReportReader);
        var harness = new Harness(options);

        (await harness.Service.GetPersonReviewAsync(
            subjectId, strangers, FullTokenScopes, AuthType.SessionCookie, days: 14)).Should().BeNull();
        (await harness.Service.GetPersonReviewAsync(
            null, strangers, FullTokenScopes, AuthType.Guest, days: 14)).Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_person_review_limited_to_24_hours_is_history_limited_and_nothing_is_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "limited", ReportReader, limitTo24Hours: true);
        var harness = new Harness(options);

        var review = await harness.Service.GetPersonReviewAsync(
            subjectId, tenantId, FullTokenScopes, AuthType.SessionCookie, days: 14);

        review!.People.Should().ContainSingle().Which.Unavailable.Should().Be(TenantReviewUnavailable.HistoryLimited);
        harness.Reads.Should().BeEmpty();
    }
}
