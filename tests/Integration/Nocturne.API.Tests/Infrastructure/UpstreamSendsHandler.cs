using Nocturne.API.Services.WriteBack;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Gives the answer of a write only once what the write sends upstream has ended. The API itself answers sooner when the
/// upstream, or the machine, is slow (<see cref="DetachedUpstreamSend.BeforeAnswerAsync"/>), and a test would then look at
/// an upstream that the write has not reached.
/// </summary>
public sealed class UpstreamSendsHandler(Func<Guid> tenantId) : DelegatingHandler
{
    private static readonly AsyncLocal<bool> HeldByTest = new();

    /// <summary>
    /// Takes the answers in the rest of this flow as they come: for a test that holds a send itself, which would
    /// otherwise wait for its own.
    /// </summary>
    public static void TakeAnswersAsTheyCome() => HeldByTest.Value = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (request.Method != HttpMethod.Get && !HeldByTest.Value)
            await DetachedUpstreamSend.EndedAsync(tenantId()).WaitAsync(cancellationToken);
        return response;
    }
}
