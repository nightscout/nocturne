using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Auth;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>A change to a public share by a caller held to no membership, whom nothing about the link bounds.</summary>
public static class ShareChanges
{
    public static async Task<ShareLinkDto> RotateAsync(this IShareLinkService shares, Guid tenantId) =>
        (await shares.RotateAsync(tenantId, allows: null, caller: null))!;

    public static Task<ShareLinkDto> DisableAsync(this IShareLinkService shares, Guid tenantId) =>
        shares.DisableAsync(tenantId, caller: null);

    public static async Task<ShareLinkDto> SetFullHistoryAsync(this IShareLinkService shares, Guid tenantId, bool fullHistory) =>
        (await shares.SetFullHistoryAsync(tenantId, fullHistory, allows: null, caller: null))!;

    public static async Task<ShareLinkDto> SetScopesAsync(
        this IShareLinkService shares, Guid tenantId, IReadOnlyList<string> scopes) =>
        (await shares.SetScopesAsync(tenantId, scopes, allows: null, caller: null))!;

    public static async Task<ShareLinkDto> SwitchScopeAsync(
        this IShareLinkService shares, Guid tenantId, string scope, bool shared) =>
        (await shares.SwitchScopeAsync(tenantId, scope, shared, allows: null, caller: null))!;
}
