// Target project: tests/Unit/Nocturne.Infrastructure.Data.Tests (folder Mappers)
using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

/// <summary>POST /api/v4/state-spans stores any metadata; one span's odd number must not fail every activity read.</summary>
[Trait("Category", "Unit")]
public class Schema_ActivityMetadataNumbers
{
    [Theory]
    [InlineData("{\"timestamp\": 1767312000000.5}")]
    [InlineData("{\"timestamp\": 1767312000000.0}")]
    [InlineData("{\"utcOffset\": 60.0}")]
    [InlineData("{\"utcOffset\": 99999999999}")]
    public void A_number_that_is_no_whole_number_does_not_throw(string metadata)
    {
        var span = StateSpanMapper.ToDomainModel(new StateSpanEntity
        {
            Id = Guid.NewGuid(),
            Category = nameof(StateSpanCategory.Exercise),
            State = "running",
            StartTimestamp = DateTime.UtcNow,
            MetadataJson = metadata,
        });

        FluentActions.Invoking(() => ActivityStateSpanMapper.ToActivity(span)).Should().NotThrow();
    }
}
