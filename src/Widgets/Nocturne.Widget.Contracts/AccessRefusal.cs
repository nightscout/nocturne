using System.Net;

namespace Nocturne.Widget.Contracts;

/// <summary>An answer of 403: the server was reached, and the account may not read what was asked for.</summary>
public static class AccessRefusal
{
    /// <summary>What a card says in place of figures it is refused, in the words of the web app.</summary>
    public const string Text = "Not available with your access";

    /// <summary>Whether <paramref name="exception"/> is a refusal, and not a lost connection or a server error.</summary>
    public static bool Is(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.Forbidden };
}
