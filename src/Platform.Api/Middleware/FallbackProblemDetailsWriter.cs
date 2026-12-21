using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Platform.Api.Middleware;

internal sealed class FallbackProblemDetailsWriter(IOptions<ProblemDetailsOptions> options) : IProblemDetailsWriter
{
    public bool CanWrite(ProblemDetailsContext context) => true;

    public async ValueTask WriteAsync(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        problem.Status ??= context.HttpContext.Response.StatusCode;
        problem.Title ??= ReasonPhrases.GetReasonPhrase(problem.Status.Value);
        problem.Type ??= "about:blank";
        options.Value.CustomizeProblemDetails?.Invoke(context);

        var response = context.HttpContext.Response;
        if (problem is HttpValidationProblemDetails httpValidation)
        {
            await response.WriteAsJsonAsync(httpValidation, ProblemJsonContext.Default.HttpValidationProblemDetails,
                "application/problem+json", context.HttpContext.RequestAborted);
        }
        else if (problem is ValidationProblemDetails validation)
        {
            await response.WriteAsJsonAsync(validation, ProblemJsonContext.Default.ValidationProblemDetails,
                "application/problem+json", context.HttpContext.RequestAborted);
        }
        else
        {
            await response.WriteAsJsonAsync(problem, ProblemJsonContext.Default.ProblemDetails,
                "application/problem+json", context.HttpContext.RequestAborted);
        }
    }
}

[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(ValidationProblemDetails))]
internal sealed partial class ProblemJsonContext : JsonSerializerContext;
