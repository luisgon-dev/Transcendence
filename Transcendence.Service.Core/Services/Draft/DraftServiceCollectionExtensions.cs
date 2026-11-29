using Microsoft.Extensions.DependencyInjection;

namespace Transcendence.Service.Core.Services.Draft;

public static class DraftServiceCollectionExtensions
{
    public static IServiceCollection AddDraftCore(this IServiceCollection services) => services
        .AddScoped<DraftEvidenceReader>()
        .AddScoped<DraftAnalysisService>()
        .AddScoped<DraftPersonalService>()
        .AddScoped<DraftBuildService>();
}
