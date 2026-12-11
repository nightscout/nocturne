using System.Collections.Frozen;

namespace Nocturne.API.Services.Telemetry;

/// <summary>
/// The route id of every page in the web app (<c>src/Web/packages/app/src/routes</c>), as SvelteKit
/// names it: the page's folder under <c>routes</c>, groups and parameter names kept. A page-view
/// beacon naming anything else is refused, so <c>page_view_counts</c> holds only these strings.
/// </summary>
/// <remarks>
/// The API build lists the page folders in the <c>Nocturne.API.PageRouteIds.txt</c> resource (the
/// <c>GeneratePageRouteIds</c> target in <c>Nocturne.API.csproj</c>), so a page added, moved or
/// removed changes this set on the next build. The wrapped-link page is in it as every page is,
/// though its viewers send no beacon: the root layout reports no view on the wrapped host, and that
/// host refuses every remote call.
/// </remarks>
public static class PageRouteIds
{
    private const string Resource = "Nocturne.API.PageRouteIds.txt";

    public static readonly FrozenSet<string> All = Read();

    /// <summary>Each line is <c>/</c> and a page's folder with a trailing slash, the root's bare.</summary>
    private static FrozenSet<string> Read()
    {
        using var stream = typeof(PageRouteIds).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"The API assembly holds no {Resource} resource.");
        using var reader = new StreamReader(stream);

        var ids = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
                ids.Add(line.Length > 1 ? line.TrimEnd('/') : line);
        }

        return ids.ToFrozenSet(StringComparer.Ordinal);
    }
}
