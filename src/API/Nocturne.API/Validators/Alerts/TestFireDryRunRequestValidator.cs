using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;

namespace Nocturne.API.Validators.Alerts;

/// <summary>Validates <see cref="TestFireDryRunRequest"/>: a name as long as a rule's, and no null channel.</summary>
public class TestFireDryRunRequestValidator : AbstractValidator<TestFireDryRunRequest>
{
    public TestFireDryRunRequestValidator()
    {
        RuleFor(x => x.Name).MaximumLength(200);
        RuleForEach(x => x.Channels).NotNull();
    }
}
