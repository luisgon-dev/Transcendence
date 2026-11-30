using Microsoft.Extensions.DependencyInjection;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.Analytics.Columnar;

public static class HistoricalColumnarRegistration
{
    public static IServiceCollection AddHistoricalColumnarArchive(this IServiceCollection services)
    {
        services.AddScoped<HistoricalColumnarArchive, DuckDbHistoricalColumnarArchive>();
        services.AddScoped<RefreshHistoricalColumnarArchiveJob>();
        return services;
    }
}
