namespace Nocturne.Connectors.Glooko.Services;

/// <summary>What one batch read of Glooko's basal records, which decides whether its temp basal publish may delete.</summary>
/// <param name="Window">
///     The window the batch asked for, on Glooko's clock; null for a cursor pass, which asks for records changed since
///     its cursors and so leaves out the ones still at Glooko.
/// </param>
/// <param name="ShortFeeds">The basal feeds this batch did not read to their end.</param>
/// <param name="MissingSeries">The basal series the V3 graph answer left out.</param>
internal sealed record GlookoBasalRead(
    (DateTime From, DateTime To)? Window,
    IReadOnlyList<string> ShortFeeds,
    IReadOnlyList<string> MissingSeries);
