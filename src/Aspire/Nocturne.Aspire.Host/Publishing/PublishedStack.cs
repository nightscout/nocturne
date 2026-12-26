using System.Globalization;
using System.Text.RegularExpressions;

namespace Nocturne.Aspire.Host.Publishing;

/// <summary>
/// Facts of the published stack that files outside the compose repeat: the installers and the
/// Home Assistant app. The AppHost declares the stack with these, and the publishers write them
/// into those files where they hold <c>@@NAME@@</c>.
/// </summary>
internal static partial class PublishedStack
{
    /// <summary>The registry path the images are pushed under, as <c>{ImageRepository}/nocturne-api</c>.</summary>
    public const string ImageRepository = "ghcr.io/nightscout/nocturne";

    /// <summary>Where the source, the releases and the issues are.</summary>
    public const string SourceRepository = "https://github.com/nightscout/nocturne";

    /// <summary>The documentation on the portal, which the deploy files link to rather than repeat.</summary>
    public const string Docs = "https://getnocturne.dev/docs";

    /// <summary>The bundled edge, as <c>{CaddyImage}:{CaddyTag}</c>.</summary>
    public const string CaddyImage = "caddy";
    public const string CaddyTag = "2";

    /// <summary>The host port of the gateway's plain HTTP, for a reverse proxy the operator runs.</summary>
    public const int ProxyPort = 8080;

    /// <summary>
    /// Aspire's default moves with its releases (18.x from 13.5). A database directory opens only
    /// with the major version that made it, so a change of major needs an upgrade path for the
    /// compose volume and for the Home Assistant app's <c>/data/postgres</c>.
    /// </summary>
    public const string PostgresImageTag = "17.12";

    /// <summary>
    /// Where the API finds <see cref="DiskProbeVolume"/>, and its <c>DbSize:DataPath</c>. The volume stays empty: it
    /// lies on the disk of the Postgres volume, so its file system says how much room the database has, and the API
    /// gets no way to the database files.
    /// </summary>
    public const string DiskProbePath = "/var/lib/nocturne-disk-probe";

    public const string DiskProbeVolume = "nocturne-disk-probe";

    /// <summary>The API setting that names the directory whose disk is reported (<c>DbSizeOptions.DataPath</c>).</summary>
    public const string DiskProbeVariable = "DbSize__DataPath";

    /// <summary>A lower-case domain name of two or more labels, none starting or ending with a hyphen.</summary>
    public const string DomainPattern = @"([a-z0-9]([a-z0-9-]*[a-z0-9])?\.)+[a-z]{2,}";

    public static string PostgresMajor => PostgresImageTag.Split('.')[0];

    /// <summary>What a <c>@@NAME@@</c> in an installer or in the Home Assistant app stands for.</summary>
    public static IReadOnlyDictionary<string, string> Placeholders { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["IMAGE_REPOSITORY"] = ImageRepository,
        ["SOURCE_REPOSITORY"] = SourceRepository,
        ["DOCS"] = Docs,
        // Fully named, for builders that do not assume Docker Hub.
        ["CADDY_IMAGE"] = $"docker.io/library/{CaddyImage}:{CaddyTag}",
        ["PROXY_PORT"] = ProxyPort.ToString(CultureInfo.InvariantCulture),
        ["POSTGRES_MAJOR"] = PostgresMajor,
        ["DOMAIN_PATTERN"] = DomainPattern,
        // Home Assistant's schema takes the domain as typed; the app lower-cases it.
        ["DOMAIN_PATTERN_ANY_CASE"] = DomainPattern.Replace("a-z", "A-Za-z", StringComparison.Ordinal),
    };

    [GeneratedRegex("@@(?<name>[A-Z][A-Z0-9_]*)@@", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    /// <summary>Writes the value of each <c>@@NAME@@</c> of a file. A name without one fails the publish.</summary>
    public static string Fill(string text, IReadOnlyDictionary<string, string> values, string file)
        => Placeholder().Replace(text, match => values.TryGetValue(match.Groups["name"].Value, out var value)
            ? value
            : throw new InvalidOperationException($"[publish] {file} holds {match.Value}, which the publisher has no value for."));
}
