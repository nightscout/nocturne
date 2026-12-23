using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

/// <summary>
/// A state span's Source is the data source that wrote it, never the uploader name an activity was
/// entered under, which the metadata keeps. A stored row whose Source is that name still reads back.
/// </summary>
[Trait("Category", "Unit")]
public class ActivityStateSpanMapperSourceTests
{
    private static readonly DateTime MidJune = new(2026, 6, 15, 8, 0, 0, DateTimeKind.Utc);

    private static Activity Exercise() => new()
    {
        Id = "activity-1",
        Type = "exercise",
        Mills = new DateTimeOffset(MidJune).ToUnixTimeMilliseconds(),
    };

    [Fact]
    public void ToStateSpan_prefers_the_connector_over_the_uploader_name()
    {
        var activity = Exercise();
        activity.DataSource = "nightscout-connector";
        activity.EnteredBy = "xdrip";

        ActivityStateSpanMapper.ToStateSpan(activity).Source.Should().Be("nightscout-connector");
    }

    [Fact]
    public void ToStateSpan_stores_no_source_for_an_activity_that_only_names_who_entered_it()
    {
        var activity = Exercise();
        activity.EnteredBy = "xdrip";

        var span = ActivityStateSpanMapper.ToStateSpan(activity);
        var read = ActivityStateSpanMapper.ToActivity(span)!;

        span.Source.Should().BeNull();
        (read.EnteredBy, read.DataSource).Should().Be(("xdrip", null));
    }

    [Fact]
    public void ToStateSpan_stores_no_source_when_neither_is_present()
    {
        ActivityStateSpanMapper.ToStateSpan(Exercise()).Source.Should().BeNull();
    }

    [Fact]
    public void ToActivity_reads_a_distance_and_an_energy_kept_as_text_the_same_on_any_server()
    {
        using var _ = new CultureScope("de-DE");
        var span = ActivityStateSpanMapper.ToStateSpan(Exercise());
        span.Metadata = new Dictionary<string, object> { ["distance"] = "5.25", ["energy"] = 310.5 };

        var activity = ActivityStateSpanMapper.ToActivity(span)!;

        (activity.Distance, activity.Energy).Should().Be((5.25, 310.5));
    }

    [Fact]
    public void ToActivity_serves_a_span_with_no_source_as_entered_by_nightscout()
    {
        var span = ActivityStateSpanMapper.ToStateSpan(Exercise());
        span.Metadata = new Dictionary<string, object> { ["notes"] = "morning walk" };

        var activity = ActivityStateSpanMapper.ToActivity(span)!;

        activity.EnteredBy.Should().Be("nightscout");
        activity.DataSource.Should().BeNull();
    }

    [Fact]
    public void ToActivity_serves_a_span_with_no_source_and_no_metadata_as_entered_by_nightscout()
    {
        var span = ActivityStateSpanMapper.ToStateSpan(Exercise());

        span.Metadata.Should().BeNull("the metadata read block is skipped, so the initializer serves the name");
        ActivityStateSpanMapper.ToActivity(span)!.EnteredBy.Should().Be("nightscout");
    }

    [Fact]
    public void ToActivity_recovers_the_uploader_name_from_a_row_written_before_the_change()
    {
        // Old-shape row: Source IS the uploader name and metadata carries no enteredBy key. Every
        // pre-existing exercise/illness/travel row looks like this. Metadata has to be non-empty
        // or the read block is skipped wholesale and the assertion pins nothing.
        var oldShape = new StateSpan
        {
            Category = StateSpanCategory.Exercise,
            State = "exercise",
            StartTimestamp = MidJune,
            Source = "xdrip",
            OriginalId = "activity-1",
            Metadata = new Dictionary<string, object> { ["notes"] = "morning walk" },
        };

        var activity = ActivityStateSpanMapper.ToActivity(oldShape)!;

        activity.Notes.Should().Be("morning walk");
        activity.EnteredBy.Should().Be("xdrip");
    }

    [Fact]
    public void ToActivity_surfaces_the_source_when_the_span_carries_no_metadata_at_all()
    {
        // A span posted through the v4 StateSpans controller can have a null metadata bag, which
        // skips the metadata read block entirely — EnteredBy has to come from the initializer.
        var noMetadata = new StateSpan
        {
            Category = StateSpanCategory.Exercise,
            State = "exercise",
            StartTimestamp = MidJune,
            Source = "xdrip",
            OriginalId = "activity-1",
        };

        ActivityStateSpanMapper.ToActivity(noMetadata)!.EnteredBy.Should().Be("xdrip");
    }

    [Fact]
    public void ToActivity_prefers_the_stashed_uploader_name_over_the_connector_source()
    {
        var span = ActivityStateSpanMapper.ToStateSpan(new Activity
        {
            Id = "activity-1",
            Type = "exercise",
            Mills = new DateTimeOffset(MidJune).ToUnixTimeMilliseconds(),
            EnteredBy = "xdrip",
            DataSource = "nightscout-connector",
        });

        ActivityStateSpanMapper.ToActivity(span)!.EnteredBy.Should().Be("xdrip");
    }

    [Fact]
    public void ToActivity_carries_the_connector_a_span_was_written_by_as_the_data_source()
    {
        var span = ActivityStateSpanMapper.ToStateSpan(new Activity
        {
            Id = "activity-1",
            Type = "exercise",
            Mills = new DateTimeOffset(MidJune).ToUnixTimeMilliseconds(),
            EnteredBy = "xdrip",
            DataSource = "nightscout-connector",
        });

        ActivityStateSpanMapper.ToActivity(span)!.DataSource.Should().Be("nightscout-connector");
    }
}
