using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Transcendence.WebAPI.Errors;

public sealed class DeclaredResponseDescriptions : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (operation.Responses == null) return;
        foreach (var declared in context.MethodInfo.GetCustomAttributes<ProducesResponseTypeAttribute>())
        {
            if (declared.Description != null &&
                operation.Responses.TryGetValue(declared.StatusCode.ToString(), out var response) && response is OpenApiResponse documented)
                documented.Description = declared.Description;
        }
    }
}
