using Microsoft.Extensions.DependencyInjection;

namespace Transcendence.Service.Core.Services.Coaching;

public static class CoachingServiceCollectionExtensions
{
    public static IServiceCollection AddCoachingCore(this IServiceCollection services)
    {
        services.AddScoped<ICoachingService, CoachingService>();
        services.AddScoped<ICoachingGoalService, CoachingGoalService>();
        return services;
    }

    public static IServiceCollection AddCoachingWorker(this IServiceCollection services)
    {
        services.AddOptions<CoachingOptions>().BindConfiguration("Analytics:Coaching");
        services.AddScoped<CoachingFactMaterializer>();
        services.AddSingleton<CoachingTelemetry>();
        return services;
    }
}
