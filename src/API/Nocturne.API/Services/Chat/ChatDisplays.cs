using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Chat;

/// <summary>Resolves the <see cref="ChatDisplay"/> of a chat message on the current site.</summary>
/// <remarks>
/// A failed read never throws, because an alert must go out without it: the units fall back to mg/dL and
/// the zone to none, and a message names the unit and the zone it uses.
/// </remarks>
public sealed class ChatDisplays(
    SubjectGlucoseUnits subjectUnits,
    ITenantGlucoseUnits siteUnits,
    ITherapySettingsResolver therapySettings,
    ILogger<ChatDisplays> logger)
{
    /// <summary>The display for the member <paramref name="readerId"/>; null for a group or a person who is not known.</summary>
    public async Task<ChatDisplay> ResolveAsync(Guid? readerId, CancellationToken ct) => new()
    {
        GlucoseUnits = await UsesMmolAsync(readerId, ct) ? GlucoseUnit.Mmol : GlucoseUnit.MgDl,
        TimeZone = await ZoneAsync(ct),
    };

    private async Task<bool> UsesMmolAsync(Guid? readerId, CancellationToken ct)
    {
        try
        {
            return readerId is { } id
                ? await subjectUnits.UsesMmolAsync(id, ct)
                : await siteUnits.UsesMmolAsync(ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "The glucose units of a chat message's reader could not be read; it shows mg/dL");
            return false;
        }
    }

    private async Task<string?> ZoneAsync(CancellationToken ct)
    {
        try
        {
            return TimeZoneHelper.ToIanaIdOrNull(await therapySettings.GetTimezoneAsync(ct: ct));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "The site's time zone could not be read; a chat message shows its times in UTC");
            return null;
        }
    }
}
