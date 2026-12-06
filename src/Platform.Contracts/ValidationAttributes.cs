using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Platform.Contracts;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class NonEmptyGuidAttribute : ValidationAttribute
{
    public NonEmptyGuidAttribute()
        : base("The {0} field must be a non-empty GUID.")
    {
    }

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null)
        {
            return ValidationResult.Success;
        }

        if (value is Guid guid && guid != Guid.Empty)
        {
            return ValidationResult.Success;
        }

        return new ValidationResult(
            FormatErrorMessage(validationContext.DisplayName),
            validationContext.MemberName is { Length: > 0 } member ? [member] : null);
    }
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class JsonObjectPayloadAttribute(int maxBytes = 65536) : ValidationAttribute
{
    public int MaxBytes { get; } = maxBytes;

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null)
        {
            return ValidationResult.Success;
        }

        if (value is not JsonElement element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return ValidationResult.Success;
        }

        var memberNames = validationContext.MemberName is { Length: > 0 } member ? new[] { member } : null;

        if (element.ValueKind != JsonValueKind.Object)
        {
            return new ValidationResult($"The {validationContext.DisplayName} field must be a JSON object.", memberNames);
        }

        if (element.GetRawText().Length > MaxBytes)
        {
            return new ValidationResult($"The {validationContext.DisplayName} field exceeds maximum serialized size of {MaxBytes} bytes.", memberNames);
        }

        return ValidationResult.Success;
    }
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class MaxItemsAttribute(int maxCount) : ValidationAttribute
{
    public int MaxCount { get; } = maxCount;

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null)
        {
            return ValidationResult.Success;
        }

        var count = value switch
        {
            System.Collections.ICollection col => col.Count,
            System.Collections.IEnumerable seq => CountEnumerable(seq),
            _ => -1
        };

        if (count > MaxCount)
        {
            var memberNames = validationContext.MemberName is { Length: > 0 } member ? new[] { member } : null;
            return new ValidationResult($"At most {MaxCount} items are allowed in {validationContext.DisplayName}.", memberNames);
        }

        return ValidationResult.Success;
    }

    private static int CountEnumerable(System.Collections.IEnumerable seq)
    {
        var count = 0;
        var enumerator = seq.GetEnumerator();
        try
        {
            while (enumerator.MoveNext())
            {
                count++;
                if (count > int.MaxValue - 1) break;
            }
        }
        finally
        {
            (enumerator as IDisposable)?.Dispose();
        }
        return count;
    }
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class PublicHttpUriAttribute : ValidationAttribute
{
    public const int MaxLength = 2048;

    public static bool TryValidate(string? raw, string fieldName, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"{fieldName} is required.";
            return false;
        }

        var trimmed = raw.Trim().Normalize(NormalizationForm.FormC);
        if (trimmed.Length > MaxLength)
        {
            error = $"{fieldName} must not exceed {MaxLength} characters.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = $"{fieldName} must be a valid absolute HTTP(S) URI.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = $"{fieldName} scheme must be http or https.";
            return false;
        }

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            error = $"{fieldName} cannot target localhost or internal hostnames.";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip) || IsPrivateOrLinkLocal(ip))
            {
                error = $"{fieldName} cannot target loopback, link-local, or private IP addresses.";
                return false;
            }
        }

        normalized = uri.AbsoluteUri;
        return true;
    }

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null)
        {
            return ValidationResult.Success;
        }

        var memberNames = validationContext.MemberName is { Length: > 0 } member ? new[] { member } : null;
        if (value is not string raw)
        {
            return new ValidationResult($"The {validationContext.DisplayName} field must be a URI string.", memberNames);
        }

        return TryValidate(raw, validationContext.DisplayName, out _, out var error)
            ? ValidationResult.Success
            : new ValidationResult(error, memberNames);
    }

    private static bool IsPrivateOrLinkLocal(IPAddress ip)
    {
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal)
        {
            return true;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10
                   || bytes[0] == 127
                   || bytes[0] == 0
                   || (bytes[0] == 169 && bytes[1] == 254)
                   || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                   || (bytes[0] == 192 && bytes[1] == 168);
        }

        return false;
    }
}

/// <summary>
/// Advertises allowed enum string values in OpenAPI without rejecting case variations at runtime.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class OpenApiAllowedValuesAttribute(params string[] values) : Attribute
{
    public IReadOnlyList<string> Values { get; } = values;
}
