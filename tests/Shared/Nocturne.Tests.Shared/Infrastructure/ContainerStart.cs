namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Limits how long the containers of a fixture may take to start, the image pull included. Testcontainers
/// lets a pull run without end, and while fixtures wait no test runs, so the hang limit CI sets on
/// <c>dotnet test</c> would stop the run without a name. This limit is the shorter one, and names what
/// did not start.
/// </summary>
public static class ContainerStart
{
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(4);

    /// <param name="what">What starts, as the subject of the failure's message.</param>
    /// <exception cref="TimeoutException"><paramref name="start"/> did not finish within the limit.</exception>
    public static async Task WithinLimitAsync(string what, Func<CancellationToken, Task> start, TimeSpan? limit = null)
    {
        var patience = limit ?? Limit;
        using var ended = new CancellationTokenSource(patience);
        try
        {
            // The wait is limited too, for a start that does not heed the token.
            await start(ended.Token).WaitAsync(ended.Token);
        }
        catch (Exception ex) when (ended.IsCancellationRequested)
        {
            throw new TimeoutException($"{what} did not start within {patience.TotalSeconds:0.#} s, the image pull included.", ex);
        }
    }
}
