using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

[Trait("Category", "Unit")]
public class UpstreamCopyTests
{
    [Theory]
    [InlineData("<html>Sign in</html>")]
    [InlineData("""{"_id":"1"}""")]
    [InlineData("""[{"_id":"1"},2]""")]
    [InlineData("""[{"_id":"1"},{"date":1}]""")]
    [InlineData("""[{"_id":1}]""")]
    public void A_body_that_is_not_a_list_of_documents_says_nothing_of_what_is_held(string body) =>
        UpstreamCopy.Parse(body).Should().BeNull();

    [Fact]
    public void A_copy_reads_its_fields_and_none_of_another_kind()
    {
        var copies = UpstreamCopy.Parse(
            """[{"_id":"1","type":"sgv","date":1764576000250.0,"utcOffset":-60,"sysTime":"t","identifier":"k","created_at":"c"},{"_id":"2","date":"1","utcOffset":null,"type":5}]""")!;

        copies.Select(c => (c.Id, c.Type, c.Date, c.UtcOffset, c.SysTime, c.Identifier, c.CreatedAt, c.IsStringId)).Should().Equal(
            ("1", "sgv", 1764576000250, -60, "t", "k", "c", false),
            ("2", null, null, null, null, null, null, false));
        copies[0].AsStringId().IsStringId.Should().BeTrue();
        copies[0].AsStringId().Id.Should().Be("1");
    }

    [Fact]
    public void A_copy_reads_a_treatment_as_the_pull_does_with_the_dose_it_could_not_read() =>
        UpstreamCopy.Parse("""[{"_id":"1","eventType":"Correction Bolus","insulin":"2,5"}]""")!.Single()
            .Read<Treatment>().UnreadDoses.Should().Be(UnreadDoses.Insulin);
}
