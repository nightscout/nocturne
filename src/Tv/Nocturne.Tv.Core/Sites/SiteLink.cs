namespace Nocturne.Tv.Core.Sites;

/// <summary>
/// The link of this TV to one person's site, as it is stored. It holds a credential: it is never logged, and
/// disconnecting removes it.
/// </summary>
/// <param name="Person">What the TV knows the person by. It is made here and means nothing to the site.</param>
/// <param name="Name">The name the TV shows them with.</param>
/// <param name="Address">The address of the site.</param>
/// <param name="ClientId">The client this TV registered as on the site.</param>
/// <param name="RefreshToken">Gets a new access token. The site replaces it with each one.</param>
/// <param name="InstallId">Names this TV to the site, the same through every registration.</param>
/// <param name="MayAcknowledge">Whether the site lets this TV acknowledge alerts.</param>
public sealed record SiteLink(
    Guid Person, string Name, Uri Address, string ClientId, string RefreshToken, string InstallId, bool MayAcknowledge = false)
{
    /// <summary>Keeps the token out of anything that prints the link.</summary>
    public override string ToString() => $"{nameof(SiteLink)} {Person}";
}

/// <summary>Keeps the links between runs, in storage only this app can read. Called from several threads.</summary>
public interface ISiteLinkStore
{
    /// <summary>Keeps the link. It does not throw when the storage fails: the alerts go on without it.</summary>
    void Save(SiteLink link);

    void Remove(Guid person);
}

/// <summary>The site no longer accepts this TV: someone disconnected it there, or it may no longer see the alerts.</summary>
public sealed class SiteLinkEndedException() : Exception("The site no longer accepts this TV.");
