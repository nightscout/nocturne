using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// A write of a state span was refused, and nothing was written, because it would leave a
/// <see cref="StateSpanCategory.DataExclusion"/> span with no end (<see cref="StateSpan.LeavesOutEveryLaterReading"/>).
/// </summary>
public sealed class DataExclusionWithoutEndException()
    : Exception($"A {nameof(StateSpanCategory.DataExclusion)} span needs an end.");
