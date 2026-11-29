using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public static class HistoricalAnalyticsRegistration
{
    public static IServiceCollection AddHistoricalAnalytics(this IServiceCollection services)
    {
        services.AddOptions<HistoricalAnalyticsOptions>().BindConfiguration("Analytics:Historical");
        services.AddScoped<IHistoricalResearchService, HistoricalResearchService>();
        return services;
    }

    public static IServiceCollection AddHistoricalAnalyticsWriter(this IServiceCollection services)
    {
        services.AddSingleton<HistoricalAnalyticsTelemetry>();
        services.AddScoped<HistoricalArchiveReplay>();
        services.AddScoped<HistoricalAnalyticsMaterializer>();
        services.AddScoped<RefreshHistoricalAnalyticsJob>();
        return services;
    }
}
