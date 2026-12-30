using System.ComponentModel;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// A stored record that no list shows and no total counts, because Nocturne took it and the record that is shown for the
/// same dose or the same carbs. That is a guess from the time and the amount: a copy can differ a little in both
/// (<see cref="DuplicateMatchingWindow"/>), and can be of the same source when that source holds an entry twice.
/// </summary>
public class HiddenCopy
{
    public Guid Id { get; set; }

    public string? DataSource { get; set; }

    public string? App { get; set; }

    public DateTime Timestamp
    {
        get => _timestamp;
        set => _timestamp = value.AsUtc();
    }

    private DateTime _timestamp;

    /// <summary><see cref="Timestamp"/> in Unix milliseconds.</summary>
    public long Mills => _timestamp.ToMills();

    [Description("Units of insulin for a bolus, grams for a carb intake.")]
    public double Amount { get; set; }
}

/// <summary>
/// A record that can stand for others, or be hidden behind one. Both members are derived and never
/// stored. They are absent from an answer unless the request asks for them with <c>includeCopies</c>: a client built on
/// an older generated Java SDK throws on a field it does not know.
/// </summary>
public interface IStandsForCopies : IV4Record
{
    /// <summary>
    /// The records hidden behind this one, oldest first, as far as the reader may read them; empty when there are none.
    /// </summary>
    IReadOnlyList<HiddenCopy>? HiddenCopies { get; set; }

    /// <summary>The ID of the record that is shown in place of this one, when this one is hidden and the reader may read that one.</summary>
    Guid? ShownAsId { get; set; }
}
