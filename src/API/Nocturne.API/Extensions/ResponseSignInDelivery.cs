using Microsoft.Extensions.Primitives;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Extensions;

/// <summary>Delivers a sign-in as the cookies of the response (<see cref="SignInOutcomeExtensions.ApplySignInAsync"/>).</summary>
public sealed class ResponseSignInDelivery(HttpContext context, OidcOptions options) : ISignInDelivery
{
    private StringValues? _cookiesBefore;

    public Task DeliverAsync(SignInOutcome outcome)
    {
        _cookiesBefore = context.Response.Headers.SetCookie;
        return context.ApplySignInAsync(outcome, options);
    }

    /// <remarks>The cookies the response already carried are kept.</remarks>
    public void Withdraw()
    {
        if (_cookiesBefore is { } before)
            context.Response.Headers.SetCookie = before;
    }
}

public static class EnrolmentSignInExtensions
{
    /// <summary>The sign-in that ends an enrolment completed by this request.</summary>
    public static EnrolmentSignIn SignInForEnrolment(
        this HttpContext context, SignInEnrolment enrolment, string deviceDescription, OidcOptions options,
        bool showsCodesWhenACodeIsOwed) =>
        new(
            enrolment,
            new SessionContext(
                DeviceDescription: deviceDescription,
                IpAddress: context.GetClientAddress(),
                UserAgent: context.Request.Headers.UserAgent.ToString()),
            context.Request.Cookies[SessionCookieExtensions.TrustedDeviceCookieName],
            new ResponseSignInDelivery(context, options),
            showsCodesWhenACodeIsOwed);
}
