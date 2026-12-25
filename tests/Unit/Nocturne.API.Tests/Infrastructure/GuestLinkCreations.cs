using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>A guest link made with no caller to read again: its maker holds what the test says.</summary>
public static class GuestLinkCreations
{
    public static Task<GuestLinkCreationResult> CreateGuestLinkAsync(
        this IGuestLinkService links, Guid dataOwnerSubjectId, CredentialMaker creator, string label, string baseUrl,
        IReadOnlySet<string> creatorScopes, IEnumerable<string>? scopes = null, bool limitTo24Hours = false) =>
        links.CreateGuestLinkAsync(
            dataOwnerSubjectId, creator, label, baseUrl, creatorScopes, caller: null, scopes, limitTo24Hours);
}
