using Xunit;

namespace Nocturne.Tests.Shared.Infrastructure;

public static class HttpResponseAssertions
{
    /// <summary>
    /// Asserts a success status and, when it is not one, reports the request, the status and the body of the answer.
    /// </summary>
    /// <remarks>
    /// Not with FluentAssertions, so that requests sent at once can each check their answer. A <c>ContainSingle().Subject</c>
    /// leaves the state of its assertion in the test's flow for the next one, and two requests started from there would
    /// both write to it: one can then fail for an answer that succeeded.
    /// </remarks>
    /// <returns>The body, read once.</returns>
    public static async Task<string> ShouldSucceedAsync(this HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.IsSuccessStatusCode,
            $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} answered {(int)response.StatusCode}: {body}");
        return body;
    }
}
