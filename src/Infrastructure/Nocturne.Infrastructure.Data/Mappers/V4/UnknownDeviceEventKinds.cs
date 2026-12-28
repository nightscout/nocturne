using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

/// <summary>
/// Reports each stored device event kind this build does not know once per process, however many rows
/// carry it. The mappers that read the kind are static, so the logger is bound once at startup
/// (<see cref="LogTo"/>); until then nothing is logged.
/// </summary>
public static partial class UnknownDeviceEventKinds
{
    private const int MaxLoggedLength = 64;

    private static readonly ConcurrentDictionary<string, byte> Reported = new(StringComparer.OrdinalIgnoreCase);
    private static ILogger _logger = NullLogger.Instance;

    /// <summary>Sends the reports to a logger of <paramref name="loggers"/>.</summary>
    public static void LogTo(ILoggerFactory loggers) =>
        _logger = loggers.CreateLogger(typeof(UnknownDeviceEventKinds).FullName!);

    internal static void Seen(string kind)
    {
        if (Reported.TryAdd(kind, 0))
            Unrecognised(_logger, FoldedText.Capped(kind, MaxLoggedLength));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "A stored device event has a kind this build does not know, \"{Kind}\", and is served as Unknown; this is reported once per kind")]
    private static partial void Unrecognised(ILogger logger, string kind);
}
