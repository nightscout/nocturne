using System.Text;
using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class AnswerLimitTests
{
    private static string Read(string text, AnswerLimit limit)
    {
        using var reader = new StreamReader(new BoundedStream(new MemoryStream(Encoding.UTF8.GetBytes(text)), limit));
        return reader.ReadToEnd();
    }

    private static string List(int records) => $"[{string.Join(',', Enumerable.Repeat("{}", records))}]";

    [Fact]
    public void The_streams_of_one_answer_share_its_length()
    {
        var limit = new AnswerLimit(maxBytes: 10);
        Read("123456", limit).Should().Be("123456");
        Read("1234", limit).Should().Be("1234");

        FluentActions.Invoking(() => Read("1", limit)).Should().Throw<HttpRequestException>()
            .Which.HttpRequestError.Should().Be(HttpRequestError.ConfigurationLimitExceeded);
    }

    [Fact]
    public void An_answer_holds_records_up_to_the_most()
    {
        var full = List(AnswerLimit.MaxRecords);
        Read(full, new AnswerLimit()).Should().HaveLength(full.Length);

        FluentActions.Invoking(() => Read(List(AnswerLimit.MaxRecords + 1), new AnswerLimit()))
            .Should().Throw<HttpRequestException>()
            .Which.HttpRequestError.Should().Be(HttpRequestError.ConfigurationLimitExceeded);
    }

    [Fact]
    public void Lists_inside_the_records_are_counted_with_the_items() =>
        FluentActions.Invoking(() => Read(
                """[{"a":{"b":[""" + string.Join(',', Enumerable.Repeat("1", AnswerLimit.MaxItems)) + "]}}]", new AnswerLimit()))
            .Should().Throw<HttpRequestException>();
}
