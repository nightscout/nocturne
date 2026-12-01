namespace Nocturne.API.Reports;

internal static class ReportTime
{
    /// <summary>A stored instant, which the database hands back with no kind, as the UTC instant it is.</summary>
    public static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Utc));

    /// <summary>A stored instant (<see cref="Utc"/>) as Unix milliseconds.</summary>
    public static long Mills(DateTime at) => Utc(at).ToUnixTimeMilliseconds();
}
