using System.Text.Json;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>The text a <see cref="WrappedLinkEntity"/> or <see cref="WrappedLinkImageEntity"/> stores for each enum.</summary>
public static class WrappedLinkMapper
{
    public static string ToColumn(WrappedLinkKind kind) => kind switch
    {
        WrappedLinkKind.Story => WrappedLinkEntity.StoryKind,
        WrappedLinkKind.Card => WrappedLinkEntity.CardKind,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static WrappedLinkKind KindOf(string column) => column switch
    {
        WrappedLinkEntity.StoryKind => WrappedLinkKind.Story,
        WrappedLinkEntity.CardKind => WrappedLinkKind.Card,
        _ => throw new ArgumentOutOfRangeException(nameof(column), column, null),
    };

    public static string ToColumn(WrappedCardFormat format) => format switch
    {
        WrappedCardFormat.Card => WrappedLinkImageEntity.CardFormat,
        WrappedCardFormat.Preview => WrappedLinkImageEntity.PreviewFormat,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>The slide kind's wire name, the one the story's JSON carries.</summary>
    public static string ToColumn(WrappedSlideKind kind) => JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(kind))!;

    /// <summary>The slide kind a column holds, or null for a wire name this build does not know.</summary>
    public static WrappedSlideKind? SlideKindOf(string? column)
    {
        if (column is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<WrappedSlideKind>(JsonSerializer.Serialize(column));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
