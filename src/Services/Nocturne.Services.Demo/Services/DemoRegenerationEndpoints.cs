namespace Nocturne.Services.Demo.Services;

/// <summary>
/// The admin endpoints that ask <see cref="DemoDataHostedService"/>'s loop to regenerate the demo data. They answer
/// 202 once the loop holds the request, and 503 with the reason when no loop will take it
/// (<see cref="DemoDataHostedService.WhyNoLoop"/>).
/// </summary>
internal static class DemoRegenerationEndpoints
{
    internal static IResult Regenerate(DemoDataHostedService service, TimeProvider time) =>
        service.RequestRegeneration()
            ? Results.Accepted(value: new { message = "Demo data regeneration requested", timestamp = time.GetUtcNow().UtcDateTime })
            : NoLoop(service);

    internal static IResult Reconfigure(DemoDataHostedService service, TimeProvider time) =>
        service.Reconfigure()
            ? Results.Accepted(value: new
            {
                message = "Demo data reconfiguration requested",
                state = service.State.ToString(),
                timestamp = time.GetUtcNow().UtcDateTime,
            })
            : NoLoop(service);

    private static IResult NoLoop(DemoDataHostedService service) =>
        Results.Problem(detail: service.WhyNoLoop, statusCode: StatusCodes.Status503ServiceUnavailable);
}
