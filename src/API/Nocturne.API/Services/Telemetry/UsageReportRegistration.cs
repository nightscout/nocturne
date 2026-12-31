using Nocturne.API.Extensions;

namespace Nocturne.API.Services.Telemetry;

public static class UsageReportRegistration
{
    /// <remarks>The job logs a failure to send itself, at debug level.</remarks>
    public static IServiceCollection AddUsageReports(this IServiceCollection services)
    {
        services.AddSingleton<UsageReportStore>();
        services.AddSingleton<UsageReportComposer>();
        services.AddSingleton(provider => UsageReportReceiver.For(
            provider.GetRequiredService<IHostEnvironment>(),
            provider.GetRequiredService<Platform.Releases.RunningRelease>(),
            provider.GetRequiredService<Platform.IDemoModeService>()));
        services.AddHttpClient(UsageReportJob.HttpClientName, client => client.Timeout = UsageReportJob.SendTimeout)
            .ForOneReceiverOnly();
        services.AddScheduledJob<UsageReportJob>();
        return services;
    }
}
