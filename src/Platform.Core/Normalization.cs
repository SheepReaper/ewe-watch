using System.Text;
using System.Text.RegularExpressions;
using Platform.Contracts;

namespace Platform.Core;

public static partial class Normalization
{
    public const int MaxTypeLength = 64;
    public const int MaxSemanticKeyLength = 256;
    public const int MaxTagLength = 64;
    public const int MaxTagsCount = 32;

    [GeneratedRegex("^[a-z0-9][a-z0-9._:-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TypeSlugRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9._:/-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    public static bool TryNormalizeType(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Type is required.";
            return false;
        }

        var candidate = raw.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        if (candidate.Length > MaxTypeLength || !TypeSlugRegex().IsMatch(candidate))
        {
            error = $"Type must match ^[a-z0-9][a-z0-9._:-]{{0,{MaxTypeLength - 1}}}$.";
            return false;
        }

        normalized = candidate;
        return true;
    }

    /// <summary>
    /// Conservative normalization: Trim + Unicode NFC. Case and internal spacing are preserved explicitly
    /// so distinct semantic identifiers are never silently merged.
    /// </summary>
    public static bool TryNormalizeSemanticKey(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Semantic key is required.";
            return false;
        }

        var candidate = raw.Trim().Normalize(NormalizationForm.FormC);
        if (candidate.Length is 0 or > MaxSemanticKeyLength)
        {
            error = $"Semantic key must be between 1 and {MaxSemanticKeyLength} characters.";
            return false;
        }

        foreach (var ch in candidate)
        {
            if (char.IsControl(ch))
            {
                error = "Semantic key must not contain control characters.";
                return false;
            }
        }

        normalized = candidate;
        return true;
    }

    public static bool TryNormalizeTags(IReadOnlyList<string>? raw, out string[] normalized, out string? error)
    {
        error = null;
        if (raw is null || raw.Count == 0)
        {
            normalized = [];
            return true;
        }

        if (raw.Count > MaxTagsCount)
        {
            normalized = [];
            error = $"At most {MaxTagsCount} tags are allowed.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(raw.Count);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                normalized = [];
                error = "Tags cannot be empty or whitespace.";
                return false;
            }

            var tag = item.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
            if (tag.Length > MaxTagLength || !TagRegex().IsMatch(tag))
            {
                normalized = [];
                error = $"Tag '{tag}' must be 1-{MaxTagLength} lowercase alphanumeric or [._:/-] characters.";
                return false;
            }

            if (seen.Add(tag))
            {
                result.Add(tag);
            }
        }

        normalized = [.. result];
        return true;
    }

    public static bool TryValidateSourceUri(string? raw, out string normalized, out string? error) =>
        PublicHttpUriAttribute.TryValidate(raw, "sourceUri", out normalized, out error);
}
