using System.Reflection;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// Serves one prebuilt controller through MVC routing, binding, filters and model validation, which
/// a direct call on the controller skips. The caller is authenticated and holds every scope unless
/// <c>scopes</c> says otherwise.
/// </summary>
internal static class ControllerPipelineHost
{
    /// <param name="controller">The instance every request is served by.</param>
    /// <param name="configureServices">Registers what the controller's filters and binders resolve; runs after the host's own services.</param>
    /// <param name="configureMvc">Adjusts the MVC options, such as the binding conventions.</param>
    /// <param name="scopes">The scopes the caller holds, in place of full access.</param>
    /// <param name="subjectId">The signed-in subject, a new one when omitted.</param>
    public static IHost For<TController>(
        TController controller,
        Action<IServiceCollection>? configureServices = null,
        Action<MvcOptions>? configureMvc = null,
        IReadOnlySet<string>? scopes = null,
        Guid? subjectId = null) where TController : ControllerBase =>
        new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddSingleton<IControllerActivator>(new FixedActivator(controller));
                    services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, SignedIn>("Test", _ => { });
                    services.AddAuthorization();
                    services.Configure<RouteOptions>(o => o.SuppressCheckForUnhandledSecurityMetadata = true);
                    services.AddControllers(options => configureMvc?.Invoke(options)).ConfigureApplicationPartManager(manager =>
                    {
                        manager.ApplicationParts.Clear();
                        manager.ApplicationParts.Add(new AssemblyPart(typeof(TController).Assembly));
                        manager.FeatureProviders.Add(new Only(typeof(TController)));
                    });
                    configureServices?.Invoke(services);
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        context.Items["GrantedScopes"] = scopes ?? new HashSet<string> { Scope.FullAccess };
                        context.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId ?? Guid.CreateVersion7() };
                        return next(context);
                    });
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                });
            })
            .Start();

    private sealed class FixedActivator(object controller) : IControllerActivator
    {
        public object Create(ControllerContext context) => controller;

        public void Release(ControllerContext context, object controller) { }
    }

    private sealed class Only(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(controller.GetTypeInfo());
        }
    }

    private sealed class SignedIn(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("Test")), "Test")));
    }
}
