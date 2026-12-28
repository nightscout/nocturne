using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Tests.Services.Realtime;

/// <summary>What clients are sent of the rows overlapping writes change, whichever write sends it.</summary>
[Trait("Category", "Unit")]
public sealed class HeldDocumentsTests
{
    private static readonly Guid Dose = Guid.CreateVersion7();
    private static readonly Guid Deleted = Guid.CreateVersion7();

    private readonly HeldDocuments _clients = new();

    [Fact]
    public void A_treatment_that_was_only_read_is_created_by_the_write_that_stored_it_and_once()
    {
        Write();

        Send(created: false, Dose).Should().BeFalse("they hold it, unless it is on its way");
        Send(created: true, Dose).Should().BeTrue("it was on its way, and a v1 client dropped the update");
        Send(created: true, Dose).Should().BeFalse("they hold it by now");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_treatment_clients_do_not_hold_is_created_once(bool created)
    {
        Write();

        Send(created, Deleted).Should().BeTrue("they do not");
        Send(created, Deleted).Should().BeFalse("they do by now");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_treatment_of_no_row_that_was_read_is_sent_as_it_is(bool created)
    {
        Write();

        Send(created, Guid.CreateVersion7()).Should().Be(created);
    }

    [Fact]
    public void A_treatment_deleted_in_the_same_send_is_created()
    {
        Write();

        _clients.Send([(Served(Dose), true)], [Served(Dose)]).Single().Should().BeTrue();
    }

    [Fact]
    public void What_a_later_write_reads_of_the_same_rows_is_not_what_clients_hold()
    {
        Write();
        _clients.Enter();

        _clients.Read([Served(Deleted)], [Deleted]);

        Send(created: true, Deleted).Should().BeTrue("the write that restored it has not told of it");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void All_is_forgotten_once_the_last_write_ends(bool created)
    {
        Write();
        _clients.Enter();
        _clients.Leave();
        Send(created: true, Deleted).Should().BeTrue();
        Send(created: true, Deleted).Should().BeFalse("a write is under way");

        _clients.Leave();

        Send(created, Deleted).Should().Be(created);
        _clients.Enter();
        _clients.Of([], [Dose, Deleted]).Should().BeEmpty();
        Send(created, Deleted).Should().Be(created);
    }

    /// <summary>Starts a write that reads a dose and a deleted one.</summary>
    private void Write()
    {
        _clients.Enter();
        _clients.Read([Served(Dose)], [Dose, Deleted]);
    }

    private bool Send(bool created, Guid row) =>
        _clients.Send([(Served(row), created)], []).Single();

    private static Treatment Served(Guid row) => new() { Id = row.ToString(), RecordId = row, Insulin = 2.35 };
}
