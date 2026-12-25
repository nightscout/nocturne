using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// A write of a state span was refused, and nothing was written, because the stored span its original id names is
/// in <paramref name="category"/>, which the writer may not write.
/// </summary>
public sealed class StateSpanCategoryRefusedException(StateSpanCategory category)
    : Exception($"The writer may not write a stored {category} span.")
{
    public StateSpanCategory Category { get; } = category;
}
