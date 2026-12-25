namespace Nocturne.Core.Models.Alerts;

/// <summary>A state a rule reads that has no recorded end and is past its <see cref="StateSpanLongestRun"/>.</summary>
/// <param name="Category">The category of the state.</param>
/// <param name="RuleCannotAlert">
/// Whether the rule cannot alert until the state is known. Otherwise it can, but its answer can be wrong, or it
/// reads the state only to close its alert or to extend a snooze.
/// </param>
public sealed record AlertOpenState(StateSpanCategory Category, bool RuleCannotAlert);
