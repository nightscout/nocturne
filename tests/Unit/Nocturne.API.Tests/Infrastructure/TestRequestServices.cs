using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Request services for a controller under test, carrying the request's
/// <see cref="ICategoryReadContext"/> as <c>MemberScopeMiddleware</c> leaves it, the MVC
/// services <c>ControllerBase.Problem</c> resolves, and a live <see cref="LiveSession"/>.
/// </summary>
public static class TestRequestServices
{
    /// <summary>
    /// Registers the base domain the address helper reads. The default is none, so an address
    /// names the request's own host.
    /// </summary>
    public static IServiceCollection AddBaseDomain(this IServiceCollection services, string baseDomain = "") =>
        services.AddSingleton<IOptions<BaseDomainOptions>>(
            Options.Create(new BaseDomainOptions { BaseDomain = baseDomain }));

    /// <summary>Request services for a caller limited to the last 24 hours.</summary>
    public static IServiceProvider HistoryClamped() => Build(clamped: true);

    /// <summary>
    /// Request services for a caller that is, or is not, limited to the last 24 hours, with any
    /// further services the action resolves, and the base domain addresses are built on.
    /// </summary>
    public static IServiceProvider Build(bool clamped, Action<IServiceCollection>? also = null, string baseDomain = "")
    {
        var category = new CategoryReadContext();
        if (clamped)
            category.ClampMemberHistory();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMvcCore();
        services.AddSingleton<ICategoryReadContext>(category);
        services.AddLiveSession();
        services.AddBaseDomain(baseDomain);
        also?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
