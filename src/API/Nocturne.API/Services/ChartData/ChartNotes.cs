using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.ChartData;

/// <summary>Reads the notes of the dashboard chart.</summary>
public interface IChartNotes
{
    /// <summary>The newest notes of the window (Unix milliseconds, bounds inclusive), newest first.</summary>
    Task<List<ChartNoteDto>> ReadAsync(long startTime, long endTime, CancellationToken ct);
}

/// <inheritdoc cref="IChartNotes"/>
/// <remarks>
/// Apart from the chart pipeline, whose data share links and reports get too: a note is free text for the members of a
/// site alone.
/// </remarks>
internal sealed class ChartNotes(INoteRepository notes, INoteAuthors authors) : IChartNotes
{
    /// <summary>More marks than a chart can show apart.</summary>
    internal const int Limit = 500;

    /// <inheritdoc />
    public async Task<List<ChartNoteDto>> ReadAsync(long startTime, long endTime, CancellationToken ct)
    {
        var found = await notes.GetForChartAsync(startTime.ToUtcDateTime(), endTime.ToUtcDateTime(), Limit, ct);
        await authors.NameAsync([.. found.Select(f => f.Note)], ct);
        return
        [
            .. found.Select(f => new ChartNoteDto
            {
                Id = f.Note.Id.ToString(),
                Time = f.Note.Mills,
                Text = ColumnText.Cut(f.Note.Text.Trim(), ChartNoteDto.TextLength),
                Author = f.Note.Author,
                StandsAlone = f.StandsAlone,
            }),
        ];
    }
}
