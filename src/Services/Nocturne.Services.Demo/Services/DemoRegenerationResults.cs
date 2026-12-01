namespace Nocturne.Services.Demo.Services;

/// <summary>
/// The answer of the admin endpoints that regenerate the demo data. A step of the regeneration that failed is an
/// upstream failure: the demo service answered, but the API it calls did not.
/// </summary>
internal static class DemoRegenerationResults
{
    internal static IResult For(DemoRegeneration outcome, Func<object> success) =>
        outcome switch
        {
            DemoRegeneration.Regenerated => Results.Ok(success()),
            DemoRegeneration.ResetFailed => Failed("The demo tenant reset failed, so nothing was seeded."),
            DemoRegeneration.SeedFailed => Failed("The demo tenant was reset, but seeding its sample data failed."),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
        };

    private static IResult Failed(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status502BadGateway);
}
