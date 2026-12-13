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
/// a direct call on the controller skips. The caller holds every scope and is authenticated.
/// </summary>
internal static class ControllerPipelineHost
{
    public static IHost For<TController>(TController controller) where TController : ControllerBase =>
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
                    services.AddControllers().ConfigureApplicationPartManager(manager =>
                    {
                        manager.ApplicationParts.Clear();
                        manager.ApplicationParts.Add(new AssemblyPart(typeof(TController).Assembly));
                        manager.FeatureProviders.Add(new Only(typeof(TController)));
                    });
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        context.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess };
                        context.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7() };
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
