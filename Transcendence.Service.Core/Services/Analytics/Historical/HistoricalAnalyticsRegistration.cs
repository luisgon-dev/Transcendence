using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Analytics.Implementations;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public static class HistoricalAnalyticsRegistration
{
    public static IServiceCollection AddHistoricalAnalytics(this IServiceCollection services)
    {
        services.AddOptions<HistoricalAnalyticsOptions>().BindConfiguration("Analytics:Historical");
        services.AddOptions<ResearchClickHouseOptions>().BindConfiguration("Analytics:ClickHouse");
        services.AddHttpClient<ResearchClickHouse>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<ResearchDimensionReader>();
        services.AddScoped<ProPlayrateProjection>();
        services.AddScoped<ChampionBuildPartition>();
        services.AddScoped<IHistoricalResearchService, HistoricalResearchService>();
        return services;
    }

    public static IServiceCollection AddHistoricalAnalyticsWriter(this IServiceCollection services)
    {
        services.AddSingleton<HistoricalAnalyticsTelemetry>();
        services.AddScoped<HistoricalArchiveReplay>();
        services.AddScoped<ChampionBuildReadBudget>();
        services.AddScoped<HistoricalAnalyticsMaterializer>();
        services.AddScoped<RefreshHistoricalAnalyticsJob>();
        services.AddScoped<HistoricalResearchPublisher>();
        services.AddScoped<PublishHistoricalResearchJob>();
        return services;
    }
}
