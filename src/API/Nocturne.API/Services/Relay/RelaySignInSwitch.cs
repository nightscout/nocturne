using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// The platform setting "Offer sign-in through Nocturne Relay", on until an administrator turns it off.
/// Off, this instance offers no sign-in through the relay even when its plan names it, and keeps every
/// other relayed service.
/// </summary>
public interface IRelaySignInSwitch
{
    Task<bool> IsOnAsync(CancellationToken ct);

    Task SetAsync(bool on, CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// A <c>platform_settings</c> row of its own category, which holds no secret and is not one of
/// <see cref="PlatformSettingsService"/>'s categories. It outlives a disconnect, unlike the relay
/// registration, so a connect again keeps the administrator's choice.
/// </remarks>
public sealed class RelaySignInSwitch(INocturneDbContextFactory contexts) : IRelaySignInSwitch
{
    /// <summary>The row's <c>category</c>.</summary>
    public const string Category = "nocturne-relay-sign-in";

    public async Task<bool> IsOnAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.PlatformSettings.AsNoTracking()
            .Where(s => s.Category == Category)
            .Select(s => (bool?)s.Enabled)
            .SingleOrDefaultAsync(ct) ?? true;
    }

    public async Task SetAsync(bool on, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.PlatformSettings.SingleOrDefaultAsync(s => s.Category == Category, ct);
        if (row is null)
            db.PlatformSettings.Add(new PlatformSettingsEntity { Id = Guid.CreateVersion7(), Category = Category, Enabled = on });
        else
            row.Enabled = on;

        await db.SaveChangesAsync(ct);
    }
}
