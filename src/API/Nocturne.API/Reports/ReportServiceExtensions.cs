using Nocturne.API.Extensions;
using Nocturne.API.Services.Identity;

namespace Nocturne.API.Reports;

internal static class ReportServiceExtensions
{
    /// <summary>
    /// The custom report engine: every dataset in this assembly, the validator and runner, the store, the catalogue and
    /// the flag fact evaluator.
    /// </summary>
    public static IServiceCollection AddCustomReports(this IServiceCollection services)
    {
        foreach (var dataset in typeof(IReportDataset).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IReportDataset).IsAssignableFrom(t)))
            services.AddSingleton(typeof(IReportDataset), dataset);
        services.AddSingleton<IReportDatasetRegistry, ReportDatasetRegistry>();
        services.AddSingleton<ReportSpecValidator>();
        services.AddSingleton<ReportSpecRunner>();
        services.AddScoped<ICustomReportCatalogue, ReportCatalogue>();
        services.AddScoped<ReportSourceRepositories>();
        services.AddScoped<ICustomReportSignalAvailability, ReportSignalAvailability>();
        services.AddScoped<ReportReadLog>();
        services.AddScoped<ReportRenderer>();
        services.AddScoped<IReportSpecStore, ReportSpecStore>();
        services.AddScoped<ICustomReportRunner, CustomReportRunner>();
        services.AddScoped<FlagFactEvaluator>();
        services.AddSingleton<FlagFactReads>();
        services.AddScoped<IViewerFlagRules, ViewerFlagRules>();
        services.AddScoped<IFlagRuleCatalogue, FlagRuleCatalogue>();
        services.AddSingleton<Goals.GoalCatalogue>();
        services.AddSingleton<Goals.IGoalCatalogue>(sp => sp.GetRequiredService<Goals.GoalCatalogue>());
        services.AddSingleton<Goals.GoalJudge>();
        services.AddSingleton<Goals.IGoalJudge>(sp => sp.GetRequiredService<Goals.GoalJudge>());
        services.AddScheduledJob<Goals.GoalJudgingJob>();
        return services;
    }
}
