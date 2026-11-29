using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Transcendence.WebAPI.Security;

public sealed class SecurityReferenceDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        foreach (var path in swaggerDoc.Paths.Values)
        foreach (var operation in path.Operations?.Values.AsEnumerable() ?? Enumerable.Empty<OpenApiOperation>())
        {
            if (operation.Security is null) continue;
            operation.Security = operation.Security.Select(requirement =>
            {
                var resolved = new OpenApiSecurityRequirement();
                foreach (var entry in requirement)
                {
                    var schemeId = entry.Key.Reference.Id ?? throw new InvalidOperationException("OpenAPI security scheme is missing an identifier.");
                    resolved[new OpenApiSecuritySchemeReference(schemeId, swaggerDoc, null)] = entry.Value;
                }
                return resolved;
            }).ToList();
        }
    }
}
