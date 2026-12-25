using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;

namespace Nocturne.API.Validators.Alerts;

/// <summary>Validates <see cref="TestFireDryRunRequest"/>: no null channel.</summary>
public class TestFireDryRunRequestValidator : AbstractValidator<TestFireDryRunRequest>
{
    public TestFireDryRunRequestValidator()
    {
        RuleForEach(x => x.Channels).NotNull();
    }
}
