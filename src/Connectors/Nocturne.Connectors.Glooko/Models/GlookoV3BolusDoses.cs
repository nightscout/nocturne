namespace Nocturne.Connectors.Glooko.Models;

/// <summary>How the doses of one V3 bolus series were read. It holds counts only, so it can be logged.</summary>
/// <param name="WithoutDelivered">The boluses Glooko sent with no delivered amount.</param>
/// <param name="WithProgrammed">Those of <paramref name="WithoutDelivered"/> that have a programmed amount.</param>
/// <param name="TookGraphValue">Those of <paramref name="WithoutDelivered"/> whose dose is the value of the graph.</param>
/// <param name="Unknown">The boluses left out because no dose is known.</param>
public sealed record GlookoV3BolusDoses(
    string Series, int Boluses, int WithoutDelivered, int WithProgrammed, int TookGraphValue, int Unknown);
