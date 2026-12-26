using System.Net.Http;
using Nocturne.API.Extensions;

namespace Nocturne.API.Services.Telemetry;

public static class UsageReportRegistration
{
    /// <remarks>
    /// The client carries nothing but the report and goes nowhere but to the receiver: no redirect, no
    /// cookie, no trace header, and none of the default handlers, since service discovery would let a
    /// <c>services</c> setting replace the address. Its loggers are off because the job logs a failure
    /// itself, at debug level.
    /// </remarks>
    public static IServiceCollection AddUsageReports(this IServiceCollection services)
    {
        services.AddSingleton<UsageReportStore>();
        services.AddSingleton<UsageReportComposer>();
        services.AddSingleton(provider => UsageReportReceiver.For(
            provider.GetRequiredService<IHostEnvironment>(),
            provider.GetRequiredService<Platform.Releases.RunningRelease>(),
            provider.GetRequiredService<Platform.IDemoModeService>()));
        services.AddHttpClient(UsageReportJob.HttpClientName, client => client.Timeout = UsageReportJob.SendTimeout)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ActivityHeadersPropagator = null,
            })
            .ConfigureAdditionalHttpMessageHandlers((handlers, _) => handlers.Clear());
        services.AddScheduledJob<UsageReportJob>();
        return services;
    }
}
