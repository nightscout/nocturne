using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>What a client sees of an action's answer: its status, and the title and detail of a problem.</summary>
internal sealed record AnswerShape(int? Status, string? Title, string? Detail)
{
    public static AnswerShape Of(IActionResult result) => result switch
    {
        ObjectResult { Value: ProblemDetails problem } refused => new(refused.StatusCode, problem.Title, problem.Detail),
        IStatusCodeActionResult answered => new(answered.StatusCode, null, null),
        _ => throw new ArgumentException($"No status on {result.GetType().Name}", nameof(result)),
    };
}
