using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Contracts;

namespace Platform.Core;

public static partial class RequestValidation
{
    public const int MaxDisplayNameLength = 128;
    public const int MaxMissionTitleLength = 256;
    public const int MaxMissionTextLength = 8192;
    public const int MaxSummaryLength = 4096;
    public const int MaxReasoningLength = 8192;
    public const int MaxMessageBodyLength = 16384;
    public const int MaxJsonPayloadBytes = 65536;

    [GeneratedRegex("^[a-zA-Z0-9_.-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyKeyRegex();

    public static bool TryParseIfMatch(string? ifMatchHeader, out long expectedRevision)
    {
        expectedRevision = 0;
        if (string.IsNullOrWhiteSpace(ifMatchHeader))
        {
            return false;
        }

        var trimmed = ifMatchHeader.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..].Trim();
        }

        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1];
        }

        if (trimmed.StartsWith("rev-", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..];
        }

        return long.TryParse(trimmed, out expectedRevision) && expectedRevision >= 1;
    }

    public static string FormatETag(long revision) => $"\"rev-{revision}\"";

    public static bool TryValidateJsonObject(JsonElement? element, string fieldName, out string jsonText, out string? error)
    {
        error = null;
        if (!element.HasValue || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            jsonText = "{}";
            return true;
        }

        if (element.Value.ValueKind != JsonValueKind.Object)
        {
            jsonText = "{}";
            error = $"{fieldName} must be a JSON object.";
            return false;
        }

        var raw = element.Value.GetRawText();
        if (raw.Length > MaxJsonPayloadBytes)
        {
            jsonText = "{}";
            error = $"{fieldName} exceeds maximum serialized size of {MaxJsonPayloadBytes} bytes.";
            return false;
        }

        jsonText = raw;
        return true;
    }

    public static bool TryParsePropertyFilter(string? raw, out string key, out string value, out string? error)
    {
        key = string.Empty;
        value = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var eq = raw.IndexOf('=');
        if (eq <= 0)
        {
            error = "Property filter must be formatted as key=value.";
            return false;
        }

        var candidateKey = raw[..eq].Trim();
        if (!PropertyKeyRegex().IsMatch(candidateKey))
        {
            error = "Property filter key contains invalid characters.";
            return false;
        }

        key = candidateKey;
        value = raw[(eq + 1)..].Trim();
        return true;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateCreateNode(
        CreateNodeRequest req,
        out string normalizedType,
        out string normalizedKey,
        out string propertiesJson,
        out string[] normalizedTags)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        normalizedType = string.Empty;
        normalizedKey = string.Empty;
        propertiesJson = "{}";
        normalizedTags = [];

        if (!Normalization.TryNormalizeType(req.Type, out normalizedType, out var typeErr))
        {
            errors["type"] = [typeErr!];
        }

        if (!Normalization.TryNormalizeSemanticKey(req.SemanticKey, out normalizedKey, out var keyErr))
        {
            errors["semanticKey"] = [keyErr!];
        }

        if (!TryValidateJsonObject(req.Properties, "properties", out propertiesJson, out var propErr))
        {
            errors["properties"] = [propErr!];
        }

        if (!Normalization.TryNormalizeTags(req.Tags, out normalizedTags, out var tagErr))
        {
            errors["tags"] = [tagErr!];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateCreateRelationship(
        CreateRelationshipRequest req,
        out string normalizedType,
        out string propertiesJson,
        out string[] normalizedTags)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        normalizedType = string.Empty;
        propertiesJson = "{}";
        normalizedTags = [];

        if (req.SourceId == Guid.Empty)
        {
            errors["sourceId"] = ["sourceId is required."];
        }

        if (req.DestinationId == Guid.Empty)
        {
            errors["destinationId"] = ["destinationId is required."];
        }

        if (!Normalization.TryNormalizeType(req.Type, out normalizedType, out var typeErr))
        {
            errors["type"] = [typeErr!];
        }

        if (!TryValidateJsonObject(req.Properties, "properties", out propertiesJson, out var propErr))
        {
            errors["properties"] = [propErr!];
        }

        if (!Normalization.TryNormalizeTags(req.Tags, out normalizedTags, out var tagErr))
        {
            errors["tags"] = [tagErr!];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateCreateEvidence(
        CreateEvidenceRequest req,
        out string normalizedUri,
        out string summary,
        out string provenanceJson)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        normalizedUri = string.Empty;
        summary = string.Empty;
        provenanceJson = "{}";

        if (req.TargetId == Guid.Empty)
        {
            errors["targetId"] = ["targetId is required."];
        }

        if (!Normalization.TryValidateSourceUri(req.SourceUri, out normalizedUri, out var uriErr))
        {
            errors["sourceUri"] = [uriErr!];
        }

        if (string.IsNullOrWhiteSpace(req.Summary))
        {
            errors["summary"] = ["summary is required."];
        }
        else
        {
            summary = req.Summary.Trim();
            if (summary.Length > MaxSummaryLength)
            {
                errors["summary"] = [$"summary must not exceed {MaxSummaryLength} characters."];
            }
        }

        if (!TryValidateJsonObject(req.Provenance, "provenance", out provenanceJson, out var provErr))
        {
            errors["provenance"] = [provErr!];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateUpsertAssessment(
        UpsertAssessmentRequest req,
        out string? reasoning)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        reasoning = null;

        if (req.TargetId == Guid.Empty)
        {
            errors["targetId"] = ["targetId is required."];
        }

        if (double.IsNaN(req.Value) || double.IsInfinity(req.Value) || req.Value < 0.0 || req.Value > 1.0)
        {
            errors["value"] = ["value must be a finite number between 0.0 and 1.0 inclusive."];
        }

        if (!string.IsNullOrWhiteSpace(req.Reasoning))
        {
            reasoning = req.Reasoning.Trim();
            if (reasoning.Length > MaxReasoningLength)
            {
                errors["reasoning"] = [$"reasoning must not exceed {MaxReasoningLength} characters."];
            }
        }

        if (req.EvidenceIds is { Count: > 32 })
        {
            errors["evidenceIds"] = ["At most 32 evidence references may be attached to an assessment."];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateCreateMessage(
        CreateMessageRequest req,
        out string body,
        out string[] normalizedTags,
        out string metadataJson)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        body = string.Empty;
        normalizedTags = [];
        metadataJson = "{}";

        if (string.IsNullOrWhiteSpace(req.Body))
        {
            errors["body"] = ["body is required."];
        }
        else
        {
            body = req.Body.Trim();
            if (body.Length > MaxMessageBodyLength)
            {
                errors["body"] = [$"body must not exceed {MaxMessageBodyLength} characters."];
            }
        }

        if (!Normalization.TryNormalizeTags(req.Tags, out normalizedTags, out var tagErr))
        {
            errors["tags"] = [tagErr!];
        }

        if (!TryValidateJsonObject(req.Metadata, "metadata", out metadataJson, out var metaErr))
        {
            errors["metadata"] = [metaErr!];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateCreateMission(
        CreateMissionRequest req,
        out string title,
        out string statement,
        out string scope,
        out string boundaries,
        out string evidenceExpectations,
        out string[] normalizedTags)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        title = ValidateRequiredText(req.Title, "title", MaxMissionTitleLength, errors);
        statement = ValidateRequiredText(req.Statement, "statement", MaxMissionTextLength, errors);
        scope = ValidateRequiredText(req.Scope, "scope", MaxMissionTextLength, errors);
        boundaries = ValidateRequiredText(req.Boundaries, "boundaries", MaxMissionTextLength, errors);
        evidenceExpectations = ValidateRequiredText(req.EvidenceExpectations, "evidenceExpectations", MaxMissionTextLength, errors);

        if (!Normalization.TryNormalizeTags(req.Tags, out normalizedTags, out var tagErr))
        {
            errors["tags"] = [tagErr!];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static IReadOnlyDictionary<string, string[]>? ValidateUpdateMission(
        UpdateMissionRequest req,
        out string? title,
        out string? statement,
        out string? scope,
        out string? boundaries,
        out string? evidenceExpectations,
        out string[]? normalizedTags,
        out string? normalizedStatus)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        title = ValidateOptionalText(req.Title, "title", MaxMissionTitleLength, errors);
        statement = ValidateOptionalText(req.Statement, "statement", MaxMissionTextLength, errors);
        scope = ValidateOptionalText(req.Scope, "scope", MaxMissionTextLength, errors);
        boundaries = ValidateOptionalText(req.Boundaries, "boundaries", MaxMissionTextLength, errors);
        evidenceExpectations = ValidateOptionalText(req.EvidenceExpectations, "evidenceExpectations", MaxMissionTextLength, errors);

        normalizedTags = null;
        if (req.Tags is not null)
        {
            if (!Normalization.TryNormalizeTags(req.Tags, out var parsedTags, out var tagErr))
            {
                errors["tags"] = [tagErr!];
            }
            else
            {
                normalizedTags = parsedTags;
            }
        }

        normalizedStatus = null;
        if (req.Status is not null)
        {
            var s = req.Status.Trim().ToLowerInvariant();
            if (s is not ("active" or "inactive" or "closed"))
            {
                errors["status"] = ["status must be 'active', 'inactive', or 'closed'."];
            }
            else
            {
                normalizedStatus = s;
            }
        }

        if (title is null && statement is null && scope is null && boundaries is null &&
            evidenceExpectations is null && normalizedTags is null && normalizedStatus is null &&
            req.AllowIndexing is null && errors.Count == 0)
        {
            errors["request"] = ["At least one updatable mission field must be supplied."];
        }

        return errors.Count == 0 ? null : errors;
    }

    private static string ValidateRequiredText(string? value, string field, int maxLength, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[field] = [$"{field} is required."];
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            errors[field] = [$"{field} must not exceed {maxLength} characters."];
        }

        return trimmed;
    }

    private static string? ValidateOptionalText(string? value, string field, int maxLength, Dictionary<string, string[]> errors)
    {
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            errors[field] = [$"{field} cannot be empty when supplied."];
            return null;
        }

        if (trimmed.Length > maxLength)
        {
            errors[field] = [$"{field} must not exceed {maxLength} characters."];
        }

        return trimmed;
    }
}
