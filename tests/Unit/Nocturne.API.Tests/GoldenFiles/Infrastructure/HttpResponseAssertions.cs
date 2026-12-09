namespace Nocturne.API.Tests.GoldenFiles.Infrastructure;

public static class HttpResponseAssertions
{
    /// <summary>
    /// Asserts a success status and, when it is not one, reports the status and the body the host answered.
    /// </summary>
    /// <returns>The body, read once.</returns>
    public static async Task<string> ShouldSucceedAsync(this HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("the host answered {0}: {1}", (int)response.StatusCode, body);
        return body;
    }
}
