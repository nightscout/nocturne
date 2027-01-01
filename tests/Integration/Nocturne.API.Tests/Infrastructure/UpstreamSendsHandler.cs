using Nocturne.API.Services.WriteBack;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Gives the answer of a write only once what the write sends upstream has ended. The API itself answers sooner when the
/// upstream, or the machine, is slow (<see cref="DetachedUpstreamSend.BeforeAnswerAsync"/>), and a test would then look at
/// an upstream that the write has not reached. A test that writes past HTTP waits with <see cref="EndedAsync"/>.
/// </summary>
public sealed class UpstreamSendsHandler(Func<Guid> tenantId) : DelegatingHandler
{
    private static readonly AsyncLocal<bool> HeldByTest = new();

    /// <summary>
    /// Waits for no send in the rest of this flow: for a test that holds one itself, which would otherwise wait for its
    /// own.
    /// </summary>
    public static void WaitForNone() => HeldByTest.Value = true;

    /// <summary>Waits for the sends for <paramref name="tenantId"/> that are under way, unless the test holds one.</summary>
    public static Task EndedAsync(Guid tenantId) => HeldByTest.Value ? Task.CompletedTask : DetachedUpstreamSend.EndedAsync(tenantId);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (request.Method != HttpMethod.Get)
            await EndedAsync(tenantId()).WaitAsync(cancellationToken);
        return response;
    }
}
