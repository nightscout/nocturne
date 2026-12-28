namespace Nocturne.Connectors.Glooko.Models;

/// <summary>How the doses of one V3 bolus series were read. It holds counts only, so it can be logged.</summary>
/// <param name="WithoutDelivered">The boluses Glooko sent with no delivered amount.</param>
/// <param name="WithProgrammed">Those of <paramref name="WithoutDelivered"/> that have a programmed amount.</param>
/// <param name="TookGraphValue">Those of <paramref name="WithoutDelivered"/> whose dose is the value of the graph.</param>
/// <param name="Unknown">The boluses left out because no dose is known.</param>
/// <param name="GraphIsDelivered">
/// The boluses sent with both amounts whose graph value agrees with the delivered one and not with the programmed one.
/// </param>
/// <param name="GraphIsProgrammed">As <paramref name="GraphIsDelivered"/>, with the two amounts the other way round.</param>
public sealed record GlookoV3BolusDoses(
    string Series, int Boluses, int WithoutDelivered, int WithProgrammed, int TookGraphValue, int Unknown,
    int GraphIsDelivered, int GraphIsProgrammed)
{
    /// <summary>The counts of two reads of one series together.</summary>
    public static GlookoV3BolusDoses operator +(GlookoV3BolusDoses a, GlookoV3BolusDoses b) => new(
        a.Series,
        a.Boluses + b.Boluses,
        a.WithoutDelivered + b.WithoutDelivered,
        a.WithProgrammed + b.WithProgrammed,
        a.TookGraphValue + b.TookGraphValue,
        a.Unknown + b.Unknown,
        a.GraphIsDelivered + b.GraphIsDelivered,
        a.GraphIsProgrammed + b.GraphIsProgrammed);
}
