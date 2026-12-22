using Microsoft.Extensions.Logging;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>Appends to the tray's log file. A line that cannot be written is dropped.</summary>
public static class TrayLog
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Nocturne",
        "tray-debug.log"
    );

    private static readonly Lock Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Writes warnings and errors to <see cref="TrayLog"/>, with an exception's message but not its stack.</summary>
public sealed class TrayLogger<T> : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and < LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        var cause = exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})";
        TrayLog.Write($"{logLevel}: {formatter(state, exception)}{cause}");
    }
}
