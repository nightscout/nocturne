using FluentValidation;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>The rules of the <see cref="SiteRequest"/> that a record's request carries.</summary>
public static class SiteRequestRules
{
    /// <summary>
    /// Requires a zone, and a record that puts something in at one: <paramref name="kindOf"/> gives the kind of site it
    /// makes, or null for none. An injection takes no orientation.
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, SiteRequest> ValidSite<T>(
        this IRuleBuilder<T, SiteRequest> rule, Func<T, SitePlacementKind?> kindOf) =>
        rule.Custom((site, context) =>
        {
            var kind = kindOf(context.InstanceToValidate);
            if (kind is null)
                context.AddFailure("Site is only for a record that puts in a set, a pod, a sensor or an injection.");
            else if (site.Zone is not { } zone || !Enum.IsDefined(zone))
                context.AddFailure("Site needs a valid zone.");
            else if (site.Orientation is { } orientation && (kind == SitePlacementKind.Injection || !Enum.IsDefined(orientation)))
                context.AddFailure("Site has an orientation that is not valid here.");
        });
}
