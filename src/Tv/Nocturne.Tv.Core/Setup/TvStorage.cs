using System.Text.Json;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Sites;

namespace Nocturne.Tv.Core.Setup;

/// <summary>
/// Keeps the links, the hidden alerts and the settings of this TV in one file. The directory has to be one that
/// only this app can read, because the links hold credentials.
/// </summary>
public sealed class TvStorage : ISiteLinkStore
{
    private readonly object _gate = new();
    private readonly string _file;
    private readonly List<Func<Stored, Stored>> _beforeRead = [];
    private Stored _stored = new();
    private bool _saved;
    private bool _wasRead;

    public TvStorage(string directory)
    {
        _file = Path.Combine(directory, "tv.json");
        _saved = TryRead();
    }

    /// <summary>
    /// Whether the file has been read. It has not when the storage failed as the app started:
    /// <see cref="SaveAgain"/> then tries again, and nothing is written over the links in it before that.
    /// </summary>
    public bool WasRead
    {
        get
        {
            lock (_gate)
                return _wasRead;
        }
    }

    public IReadOnlyList<SiteLink> Links => ToLinks(_stored.Links);

    /// <summary>
    /// The links in the file whose site was connected again before the file could be read. They are not kept, but
    /// their sites still list them.
    /// </summary>
    public IReadOnlyList<SiteLink> Replaced { get; private set; } = [];

    public AlertScreenSettings Settings
    {
        get => new(_stored.From, _stored.Sound);
        set
        {
            // Only what changes, so that the other one in a file that is read later stays.
            var (from, sound) = (value.From != _stored.From, value.Sound != _stored.Sound);
            Change(s => s with { From = from ? value.From : s.From, Sound = sound ? value.Sound : s.Sound });
        }
    }

    /// <summary>
    /// Whether the file has everything, and the TV has everything in the file. That is not so when the TV is out
    /// of space, or the file could not be read: what is in memory then works on, until the app starts again.
    /// </summary>
    public bool Saved
    {
        get
        {
            lock (_gate)
                return _saved;
        }
    }

    /// <summary>Reads and writes what could not be read or written before.</summary>
    public void SaveAgain()
    {
        if (!Saved)
            Change(s => s);
    }

    /// <summary>Keeps the link in place of any other to the same site.</summary>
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
                ? [.. s.Links.Select(l => l.Person == link.Person ? stored with { Hidden = l.Hidden } : l)]
                : [.. s.Links.Where(l => l.Address != stored.Address), stored],
        });
    }

    public void Remove(Guid person) =>
        Change(s => s with { Links = [.. s.Links.Where(l => l.Person != person)] });

    public IReadOnlyCollection<Guid> HiddenOf(Guid person) =>
        _stored.Links.FirstOrDefault(l => l.Person == person)?.Hidden ?? [];

    /// <summary>Writes only when something changed: it is called after every read of a site.</summary>
    public void KeepHidden(Guid person, IReadOnlyCollection<Guid> alerts)
    {
        lock (_gate)
        {
            if (_stored.Links.Any(l => l.Person == person && !new HashSet<Guid>(alerts).SetEquals(l.Hidden)))
                Change(s => s with { Links = [.. s.Links.Select(l => l.Person == person ? l with { Hidden = [.. alerts] } : l)] });
        }
    }

    /// <summary>Writes a whole new file before it replaces the old one, so losing power leaves one of the two.</summary>
    private void Change(Func<Stored, Stored> change)
    {
        lock (_gate)
        {
            _stored = change(_stored);
            if (!_wasRead)
            {
                _beforeRead.Add(change);
                if (!TryRead())
                    return;
            }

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

    /// <summary>Takes over what is in the file, with what was changed here before it could be read.</summary>
    private bool TryRead()
    {
        try
        {
            var inFile = Read(_file) ?? new Stored();
            _stored = _beforeRead.Aggregate(inFile, (stored, change) => change(stored));
            Replaced = ToLinks(inFile.Links.Where(l => _stored.Links.All(kept => kept.Person != l.Person)));
            _beforeRead.Clear();
            _wasRead = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file can still hold every link, so it is left as it is.
        }

        return _wasRead;
    }

    private static IReadOnlyList<SiteLink> ToLinks(IEnumerable<StoredLink> links) =>
        [.. links.Select(l => new SiteLink(l.Person, l.Name, new Uri(l.Address), l.ClientId, l.RefreshToken, l.InstallId, l.MayAcknowledge))];

    private static Stored? Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Stored>(File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException or DirectoryNotFoundException)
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
        public Guid[] Hidden { get; init; } = [];
    }
}
