using Nocturne.API.Services.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>What clients are sent of the rows overlapping writes change, whichever write sends it.</summary>
[Trait("Category", "Unit")]
public sealed class HeldTreatmentsTests
{
    private static readonly StoredTreatmentRow Dose = new(typeof(Bolus), Guid.CreateVersion7());
    private static readonly StoredTreatmentRow Deleted = new(typeof(Bolus), Guid.CreateVersion7());

    private readonly HeldTreatments _clients = new();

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

        Send(created, new StoredTreatmentRow(typeof(Bolus), Guid.CreateVersion7())).Should().Be(created);
    }

    [Fact]
    public void A_treatment_deleted_in_the_same_send_is_created()
    {
        Write();

        _clients.Send([new ServedChange(Served(Dose), Created: true)], [Served(Dose)]).Single().Created.Should().BeTrue();
    }

    [Fact]
    public void What_a_later_write_reads_of_the_same_rows_is_not_what_clients_hold()
    {
        Write();
        _clients.Enter();

        _clients.Read(new ServedRows([Deleted], [Deleted], [Served(Deleted)]));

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
        _clients.Of([new ServedRows([Dose], [Dose, Deleted], [])]).Should().BeEmpty();
        Send(created, Deleted).Should().Be(created);
    }

    /// <summary>Starts a write that reads a dose and a deleted one.</summary>
    private void Write()
    {
        _clients.Enter();
        _clients.Read(new ServedRows([Dose, Deleted], [Dose, Deleted], [Served(Dose)]));
    }

    private bool Send(bool created, StoredTreatmentRow row) =>
        _clients.Send([new ServedChange(Served(row), created)], []).Single().Created;

    private static Treatment Served(StoredTreatmentRow row) => new() { Id = row.Id.ToString(), RecordId = row.Id, Insulin = 2.35 };
}
