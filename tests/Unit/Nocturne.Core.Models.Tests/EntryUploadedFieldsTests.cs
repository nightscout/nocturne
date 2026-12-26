using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary><see cref="EntryUploadedFields"/>: a stored entry is served with the fields its uploader sent, also after an edit.</summary>
[Trait("Category", "Unit")]
public class EntryUploadedFieldsTests
{
    private static Entry Served(Entry stored)
    {
        var served = new Entry();
        EntryUploadedFields.Restore(served, EntryUploadedFields.Keep(stored));
        return served;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void Read_only_is_served_as_sent(bool? sent) =>
        Served(new Entry { IsReadOnly = sent }).IsReadOnly.Should().Be(sent);

    [Fact]
    public void An_entry_written_back_as_served_keeps_its_units_and_its_stored_created_at()
    {
        var served = Served(new Entry { Units = "mg/dl", CreatedAt = "2026-05-28T20:26:40.000Z", CreatedAtIsStored = true });

        var again = Served(served);

        again.Units.Should().Be("mg/dl");
        again.CreatedAt.Should().Be("2026-05-28T20:26:40.000Z");
    }

    [Fact]
    public void A_created_at_that_is_not_part_of_the_stored_document_is_not_served() =>
        Served(new Entry { CreatedAt = "2026-05-28T20:26:40.000Z" }).CreatedAt.Should().BeNull();
}
