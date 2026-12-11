namespace Nocturne.API.Reports;

/// <summary>
/// A dataset some of whose live flag facts are judged on the reads the People overview already made for a person
/// (<see cref="FlagLiveReads"/>), on every call, rather than on a kept read of the dataset.
/// </summary>
internal interface ILiveFactDataset : IReportDataset
{
    /// <summary>Whether <paramref name="fact"/> is one of those facts.</summary>
    bool JudgedOnLiveReads(ReportField fact);

    /// <summary>
    /// The stat tiles' row holding <paramref name="facts"/>, each one <see cref="JudgedOnLiveReads"/> takes, for a range
    /// from <paramref name="from"/> to <paramref name="now"/>, with what it took from <paramref name="live"/> recorded
    /// in <paramref name="readLog"/>. Null when <paramref name="live"/> cannot say what a read of the dataset would
    /// give, so the facts are judged on a kept read.
    /// </summary>
    Dictionary<string, object?>? LiveRowOf(
        FlagLiveReads live, IReadOnlyList<ReportField> facts, DateTimeOffset from, DateTimeOffset now, ReportReadLog readLog);
}
