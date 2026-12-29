using System.Text.Json;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Sites;

namespace Nocturne.Tv.Core.Setup;

/// <summary>
/// Keeps the links and the settings of this TV in one file. The directory has to be one that
/// only this app can read, because the links hold credentials.
/// </summary>
public sealed class TvStorage : ISiteLinkStore
{
    private readonly object _gate = new();
    private readonly string _file;
    private Stored _stored;
    private bool _saved = true;

    public TvStorage(string directory)
    {
        _file = Path.Combine(directory, "tv.json");
        _stored = Read(_file) ?? new Stored();
    }

    public IReadOnlyList<SiteLink> Links =>
        [.. _stored.Links.Select(l => new SiteLink(l.Person, l.Name, new Uri(l.Address), l.ClientId, l.RefreshToken, l.InstallId, l.MayAcknowledge))];

    public AlertScreenSettings Settings
    {
        get => new(_stored.From, _stored.Sound);
        set => Change(s => s with { From = value.From, Sound = value.Sound });
    }

    /// <summary>
    /// Whether the file has everything. It has not when the TV is out of space: what is in memory then works on,
    /// until the app starts again.
    /// </summary>
    public bool Saved
    {
        get
        {
            lock (_gate)
                return _saved;
        }
    }

    /// <summary>Writes what could not be written before.</summary>
    public void SaveAgain()
    {
        if (!Saved)
            Change(s => s);
    }

    public void Save(SiteLink link)
    {
        var stored = new StoredLink
        {
            Person = link.Person,
            Name = link.Name,
            Address = link.Address.AbsoluteUri,
            ClientId = link.ClientId,
            RefreshToken = link.RefreshToken,
            InstallId = link.InstallId,
            MayAcknowledge = link.MayAcknowledge,
        };
        // In place, so people keep their order on the screen when a token is renewed.
        Change(s => s with
        {
            Links = s.Links.Any(l => l.Person == link.Person)
                ? [.. s.Links.Select(l => l.Person == link.Person ? stored : l)]
                : [.. s.Links, stored],
        });
    }

    public void Remove(Guid person) =>
        Change(s => s with { Links = [.. s.Links.Where(l => l.Person != person)] });

    /// <summary>Writes a whole new file before it replaces the old one, so losing power leaves one of the two.</summary>
    private void Change(Func<Stored, Stored> change)
    {
        lock (_gate)
        {
            _stored = change(_stored);
            try
            {
                Write();
                _saved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _saved = false;
            }
        }
    }

    private void Write()
    {
        var written = _file + ".new";
        using (var stream = new FileStream(written, FileMode.Create, FileAccess.Write))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_stored);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(_file))
            File.Replace(written, _file, null);
        else
            File.Move(written, _file);
    }

    private static Stored? Read(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(file)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Stored : IReadFromJson
    {
        public AlertSeverity From { get; init; } = new AlertScreenSettings().From;
        public bool Sound { get; init; } = new AlertScreenSettings().Sound;
        public StoredLink[] Links { get; init; } = [];
    }

    private sealed record StoredLink : IReadFromJson
    {
        public Guid Person { get; init; }
        public string Name { get; init; } = "";
        public string Address { get; init; } = "";
        public string ClientId { get; init; } = "";
        public string RefreshToken { get; init; } = "";
        public string InstallId { get; init; } = "";
        public bool MayAcknowledge { get; init; }
    }
}
