using System.Text.Json;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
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
    private Stored _stored = new();
    private bool _saved = true;
    private bool _wasRead;

    public TvStorage(string directory)
    {
        _file = Path.Combine(directory, "tv.json");
        TryRead();
    }

    /// <summary>
    /// Whether the file has been read. It has not when the storage failed as the app started:
    /// <see cref="SaveAgain"/> then tries again. Until it has, nothing can be changed, because the file can
    /// still hold every link.
    /// </summary>
    public bool WasRead
    {
        get
        {
            lock (_gate)
                return _wasRead;
        }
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

    /// <summary>Reads and writes what could not be read or written before.</summary>
    public void SaveAgain()
    {
        lock (_gate)
        {
            if (!_wasRead)
                TryRead();
            else if (!_saved)
                Change(s => s);
        }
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
                ? [.. s.Links.Select(l => l.Person == link.Person ? stored with { Hidden = l.Hidden, Switched = l.Switched } : l)]
                : [.. s.Links, stored],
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

    /// <summary>The parts of the chart to show for <paramref name="person"/>, whose choices are kept apart from those for others.</summary>
    public IReadOnlyCollection<ChartPart> PartsOf(Guid person)
    {
        var switched = _stored.Links.FirstOrDefault(l => l.Person == person)?.Switched ?? [];
        return [.. AllParts.Where(p => TreatmentChart.ShowsAtFirst(p) != switched.Contains(p.ToString()))];
    }

    /// <summary>Shows a part of the chart of <paramref name="person"/> that was hidden, or hides one that was shown.</summary>
    public void Switch(Guid person, ChartPart part)
    {
        var name = part.ToString();
        Change(s => s with
        {
            Links =
            [
                .. s.Links.Select(l => l.Person != person ? l
                    : l with { Switched = l.Switched.Contains(name) ? [.. l.Switched.Where(n => n != name)] : [.. l.Switched, name] }),
            ],
        });
    }

    private static readonly ChartPart[] AllParts = (ChartPart[])Enum.GetValues(typeof(ChartPart));

    /// <summary>Writes a whole new file before it replaces the old one, so losing power leaves one of the two.</summary>
    private void Change(Func<Stored, Stored> change)
    {
        lock (_gate)
        {
            if (!_wasRead)
                return;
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

    private void TryRead()
    {
        try
        {
            _stored = Read(_file) ?? new Stored();
            _wasRead = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is tried again (SaveAgain).
        }
    }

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

        /// <summary>The parts of the chart that are not as they are at first, by name: a number would mean another part once one is added.</summary>
        public string[] Switched { get; init; } = [];
    }
}
