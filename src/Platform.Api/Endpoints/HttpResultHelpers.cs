using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Endpoints;

public static class HttpResultHelpers
{
    public static bool TryGetIdempotencyKey(HttpContext http, out string key)
    {
        var values = http.Request.Headers["Idempotency-Key"];
        key = values.ToString();
        return values.Count == 1 && Idempotency.IsValidKey(key);
    }

    public static bool WantsHtml(HttpRequest req)
    {
        var accept = req.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase) &&
               !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }

    public static bool WantsMarkdown(HttpRequest req) =>
        req.Headers.Accept.ToString().Contains("text/markdown", StringComparison.OrdinalIgnoreCase);

    public static IResult MarkdownResult(HttpContext http, string markdown, int statusCode = 200)
    {
        AddVaryAccept(http);
        var estimatedTokens = Math.Max(1, (markdown.Length + 3) / 4);
        http.Response.Headers["x-markdown-tokens"] = estimatedTokens.ToString(CultureInfo.InvariantCulture);
        return Results.Text(markdown, "text/markdown; charset=utf-8", Encoding.UTF8, statusCode);
    }

    public static void AddVaryAccept(HttpContext http)
    {
        var existing = http.Response.Headers.Vary;
        if (!existing.Any(static v => string.Equals(v, "Accept", StringComparison.OrdinalIgnoreCase)))
        {
            http.Response.Headers.Append("Vary", "Accept");
        }
    }

    public static async Task<IResult?> EnforceAgentQuotaAsync(
        HttpContext http,
        IQuotaService quotaService,
        QuotaOptions quotaOptions,
        Guid agentId,
        string quotaKind,
        long workUnits,
        CancellationToken ct)
    {
        var globalRes = await quotaService.TryConsumeAsync(
            "global:requests", quotaOptions.GlobalRequestsPerWindow, quotaOptions.GlobalRequestsPerWindow * 10, workUnits, ct);
        if (!globalRes.IsSuccess)
        {
            return Problem(http, globalRes.Error!);
        }

        var (maxReq, maxWork) = quotaKind switch
        {
            "mission_create" => (quotaOptions.AgentMissionCreatesPerWindow, quotaOptions.AgentMissionCreatesPerWindow * 2),
            "write" => (quotaOptions.AgentWritesPerWindow, quotaOptions.AgentWritesPerWindow * 4),
            "graph" => (quotaOptions.AgentReadsPerWindow, quotaOptions.AgentGraphWorkUnitsPerWindow),
            "poll" => (quotaOptions.AgentMessagePollsPerWindow, quotaOptions.AgentMessagePollsPerWindow),
            _ => (quotaOptions.AgentReadsPerWindow, quotaOptions.AgentReadsPerWindow * 2)
        };

        var agentRes = await quotaService.TryConsumeAsync($"agent:{agentId:N}:{quotaKind}", maxReq, maxWork, workUnits, ct);
        if (!agentRes.IsSuccess)
        {
            return Problem(http, agentRes.Error!);
        }

        return null;
    }

    public static IResult Problem(HttpContext http, ServiceError err)
    {
        var status = err.Kind switch
        {
            ErrorKind.Validation => StatusCodes.Status400BadRequest,
            ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ErrorKind.NotFound => StatusCodes.Status404NotFound,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            ErrorKind.PreconditionFailed => StatusCodes.Status412PreconditionFailed,
            ErrorKind.RateLimited => StatusCodes.Status429TooManyRequests,
            _ => StatusCodes.Status500InternalServerError
        };

        if (status == 429 && err.RetryAfterSeconds is int retry)
        {
            http.Response.Headers.RetryAfter = retry.ToString();
        }

        Dictionary<string, object?>? extensions = err.Links is { Count: > 0 }
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["links"] = JsonSerializer.SerializeToElement([.. err.Links], PlatformJsonSerializerContext.Default.LinkDtoArray)
            }
            : null;

        var type = $"https://ewe-watch.invalid/errors/{err.Kind.ToString().ToLowerInvariant()}";
        if (err.Errors is { Count: > 0 })
        {
            return Results.ValidationProblem(
                err.Errors,
                detail: err.Detail,
                instance: http.Request.Path,
                statusCode: status,
                title: err.Title,
                type: type,
                extensions: extensions);
        }

        return Results.Problem(
            detail: err.Detail,
            instance: http.Request.Path,
            statusCode: status,
            title: err.Title,
            type: type,
            extensions: extensions);
    }

    public static IResult OkWithETag<T>(HttpContext http, T dto, long revision, JsonTypeInfo<T> typeInfo)
    {
        var etag = RequestValidation.FormatETag(revision);
        if (http.Request.Headers.IfNoneMatch.Any(v => string.Equals(v, etag, StringComparison.Ordinal)))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        http.Response.Headers.ETag = etag;
        return Results.Json(dto, typeInfo);
    }
}
