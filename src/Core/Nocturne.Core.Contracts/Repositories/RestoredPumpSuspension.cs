using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>A suspension <see cref="IStateSpanRepository.RestoreEditedPumpSuspensionsAsync"/> restored.</summary>
/// <param name="Span">The suspension, as restored.</param>
/// <param name="EndEdited">Whether a person set its end.</param>
public sealed record RestoredPumpSuspension(StateSpan Span, bool EndEdited);
