using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

public class MyLifeArchiveReaderTests
{
    [Fact]
    public void The_files_of_an_archive_are_read_within_one_limit()
    {
        var archive = MyLifeArchives.Encrypted("[{}]", "[{}]");

        MyLifeArchiveReader.Read<MyLifeEvent>(archive, new AnswerLimit(maxBytes: 8)).Should().HaveCount(2);

        FluentActions.Invoking(() => MyLifeArchiveReader.Read<MyLifeEvent>(archive, new AnswerLimit(maxBytes: 7)))
            .Should().Throw<HttpRequestException>();
    }
}
