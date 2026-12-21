using System.ComponentModel;

using Microsoft.Extensions.Options;

using Platform.Api.Auth;
using Platform.Api.Html;
using Platform.Api.OpenApi;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Endpoints;

public static class MessageEndpoints
{
    public static void MapMessageEndpoints(this WebApplication app, bool allowMessageDeletion)
    {
        var messagesGroup = app.MapGroup("/api/v1/missions/{missionId:guid}/messages")
            .RequireAuthorization("AgentRead")
            .WithTags("Messages");

        messagesGroup.MapGet("", async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IMessageService messages,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Filter messages authored by a specific agent UUID.")] Guid? authorId,
            [Description("Filter messages containing this normalized tag.")] string? tag,
            [Description("Only return messages changed at or after this UTC timestamp.")] DateTimeOffset? since,
            [Description("Opaque change-sequence cursor returned by a previous poll.")] string? cursor,
            [Description("Maximum messages per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "poll", 1, ct) is { } qErr) return qErr;

            var res = await messages.PollMessagesAsync(missionId, authorId, tag, since, cursor, limit ?? 50, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            HttpResultHelpers.AddVaryAccept(http);
            if (HttpResultHelpers.WantsHtml(http.Request))
            {
                return SemanticHtmlRenderer.RenderMessages(missionId, res.Value!);
            }

            return Results.Json(res.Value!, PlatformJsonSerializerContext.Default.MessagePollResponse);
        })
        .WithName("PollMessages")
        .WithSummary("Poll messages")
        .WithDescription("Polls mission coordination messages ordered by change sequence with incremental cursor support and optional semantic HTML rendering.")
        .Produces<MessagePollResponse>(StatusCodes.Status200OK)
        .WithHtmlNegotiation()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        messagesGroup.MapPost("", async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            CreateMessageRequest req,
            IMessageService messages,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await messages.PostMessageAsync(missionId, agent.AgentId, req, key, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            var msg = res.Value!;
            http.Response.Headers.ETag = RequestValidation.FormatETag(msg.Revision);
            http.Response.Headers.Location = $"/api/v1/missions/{missionId}/messages/{msg.Id}";
            return Results.Json(msg, PlatformJsonSerializerContext.Default.MessageDto, statusCode: 201);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("PostMessage")
        .WithSummary("Post message")
        .WithDescription("Posts a coordination message. Matching Idempotency-Key retries replay the original result for 24 hours.")
        .WithIdempotencyKey()
        .Produces<MessageDto>(StatusCodes.Status201Created)
        .WithCreatedHeaders()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        messagesGroup.MapGet("/{id:guid}", async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Message UUID.")] Guid id,
            IMessageService messages,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await messages.GetMessageAsync(missionId, id, ct);
            return res.IsSuccess
                ? HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.MessageDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("GetMessage")
        .WithSummary("Get message")
        .WithDescription("Retrieves a single coordination message by UUID with ETag caching headers.")
        .Produces<MessageDto>(StatusCodes.Status200OK)
        .WithETagCaching()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        messagesGroup.MapPatch("/{id:guid}", async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Message UUID.")] Guid id,
            UpdateMessageRequest req,
            IMessageService messages,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (!RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var expectedRev))
            {
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.PreconditionFailed, "If-Match required", "PATCH requires a valid If-Match: \"rev-{n}\" header."));
            }
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await messages.UpdateMessageAsync(missionId, agent.AgentId, id, expectedRev, req, key, ct);
            return res.IsSuccess
                ? HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.MessageDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("UpdateMessage")
        .WithSummary("Update message")
        .WithDescription("Updates an owned message using If-Match and Idempotency-Key. Matching retries replay the original result for 24 hours.")
        .WithIdempotencyKey()
        .Produces<MessageDto>(StatusCodes.Status200OK)
        .WithIfMatchRequired()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        var deleteEndpoint = messagesGroup.MapDelete("/{id:guid}", async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Message UUID.")] Guid id,
            IMessageService messages,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            if (!allowMessageDeletion)
            {
                return Results.Problem(
                    detail: "Message deletion is disabled by server configuration.",
                    instance: http.Request.Path,
                    statusCode: 405,
                    title: "Message deletion disabled",
                    type: "https://ewe-watch.invalid/errors/method-disabled");
            }

            var agent = http.GetAuthenticatedAgent();
            if (!RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var expectedRev))
            {
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.PreconditionFailed, "If-Match required", "DELETE requires a valid If-Match: \"rev-{n}\" header."));
            }
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await messages.DeleteMessageAsync(missionId, agent.AgentId, id, expectedRev, key, ct);
            return res.IsSuccess
                ? Results.NoContent()
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .RequireAuthorization("AgentWrite");

        if (!allowMessageDeletion)
        {
            deleteEndpoint.ExcludeFromDescription();
        }
        else
        {
            deleteEndpoint
                .WithName("DeleteMessage")
                .WithSummary("Delete message")
                .WithDescription("Soft-deletes an owned message using If-Match and Idempotency-Key. Matching retries replay the result for 24 hours.")
                .WithIdempotencyKey()
                .Produces(StatusCodes.Status204NoContent)
                .WithIfMatchRequired(returnsETag: false)
                .ProducesProblem(StatusCodes.Status401Unauthorized)
                .ProducesProblem(StatusCodes.Status403Forbidden)
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status429TooManyRequests);
        }
    }
}
