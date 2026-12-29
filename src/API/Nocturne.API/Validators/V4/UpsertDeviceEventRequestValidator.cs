using FluentValidation;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertDeviceEventRequest"/> for the V4 device event upsert endpoint.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Timestamp must be a valid non-default <see cref="DateTimeOffset"/>.</description></item>
/// <item><description>The header rules of <see cref="RecordColumnRules"/>: caps on DataSource, SyncIdentifier, Device and App, and DataSource required when SyncIdentifier is supplied.</description></item>
/// <item><description>EventType must be a valid <see cref="DeviceEventType"/> enum value other than <see cref="DeviceEventType.Unknown"/>.</description></item>
/// <item><description>Notes capped at 10,000 characters.</description></item>
/// </list>
/// </remarks>
/// <seealso cref="UpsertDeviceEventRequest"/>
/// <seealso cref="Controllers.V4.Devices.DeviceEventController"/>
public class UpsertDeviceEventRequestValidator : AbstractValidator<UpsertDeviceEventRequest>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UpsertDeviceEventRequestValidator"/> class
    /// and configures all validation rules for device event upserts.
    /// </summary>
    public UpsertDeviceEventRequestValidator()
    {
        RuleFor(x => x.RecordId).ChosenRecordId(x => x.SyncIdentifier);
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.EventType)
            .IsInEnum().WithMessage("EventType must be a valid device event type")
            .NotEqual(DeviceEventType.Unknown).WithMessage("EventType must name a kind of device event; Unknown is only how a read shows a stored kind this build does not know");
        RuleFor(x => x.Notes).MaximumLength(10000).When(x => x.Notes is not null);
        RuleFor(x => x.SyncIdentifier).WithinSyncIdentifier();
        RuleFor(x => x.DataSource).DataSourceRequiredWithSyncIdentifier(x => x.SyncIdentifier);
        RuleFor(x => x.Site!).ValidSite(x => SiteEvents.KindInsertedBy(x.EventType)).When(x => x.Site is not null);
    }
}
