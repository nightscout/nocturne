namespace Nocturne.API.Attributes;

/// <summary>
/// The most list items a JSON body of the decorated controller or action may hold, over all its lists, in
/// place of <see cref="Filters.JsonBodySizeFilter.MaxItems"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class JsonBodyItemsAttribute(int max) : Attribute
{
    public int Max { get; } = max;
}
