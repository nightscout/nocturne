using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Chat;

/// <summary>Resolves the <see cref="ChatDisplay"/> of a chat message on the current site.</summary>
/// <remarks>
/// An alert must go out without this, so a read that fails, or all together taking longer than
/// <see cref="ReadLimit"/>, never throws: the units fall back to mg/dL, and the zone and the clock to none. That is
/// safe because a message always names the unit and the zone it uses. The clock is read last, because a message
/// without it is still exact.
/// </remarks>
public sealed class ChatDisplays(
    SubjectGlucoseUnits subjectUnits,
    ITenantGlucoseUnits siteUnits,
    ITherapySettingsResolver therapySettings,
    SubjectTimeFormat timeFormat,
    TimeProvider time,
    ILogger<ChatDisplays> logger)
{
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(2);

    /// <summary>The display for the member <paramref name="readerId"/>; null for a group or a person who is not known.</summary>
    public async Task<ChatDisplay> ResolveAsync(Guid? readerId, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(ReadLimit, time);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        return new()
        {
            GlucoseUnits = await UsesMmolAsync(readerId, read.Token, ct) ? GlucoseUnit.Mmol : GlucoseUnit.MgDl,
            TimeZone = await ZoneAsync(read.Token, ct),
            TimeFormat = await TimeFormatAsync(readerId, read.Token, ct),
        };
    }

    private async Task<bool> UsesMmolAsync(Guid? readerId, CancellationToken read, CancellationToken ct)
    {
        try
        {
            return readerId is { } id
                ? await subjectUnits.UsesMmolAsync(id, read)
                : await siteUnits.UsesMmolAsync(read);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "The glucose units of a chat message's reader could not be read; it shows mg/dL");
            return false;
        }
    }

    private async Task<string?> ZoneAsync(CancellationToken read, CancellationToken ct)
    {
        try
        {
            return TimeZoneHelper.ToIanaIdOrNull(await therapySettings.GetTimezoneAsync(ct: read));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "The site's time zone could not be read; a chat message shows its times in UTC");
            return null;
        }
    }

    private async Task<TimeFormatPreference?> TimeFormatAsync(Guid? readerId, CancellationToken read, CancellationToken ct)
    {
        try
        {
            return await timeFormat.ResolveAsync(readerId, read);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "The clock format of a chat message's reader could not be read; it shows the default format");
            return null;
        }
    }
}
