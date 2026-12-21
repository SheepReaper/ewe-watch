using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Platform.Core;

public sealed record MutationIdempotency(
    string PrincipalKind,
    Guid PrincipalId,
    string Operation,
    string Key,
    byte[] RequestFingerprint);

public static class Idempotency
{
    public static bool IsValidKey(string? key) =>
        key is { Length: >= 1 and <= 128 } && key.All(static c => c is >= '!' and <= '~' and not ',');

    public static byte[] Fingerprint<T>(T body, JsonTypeInfo<T> typeInfo, params string[] coordinates)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("body");
            JsonSerializer.Serialize(writer, body, typeInfo);
            writer.WriteStartArray("coordinates");
            foreach (var coordinate in coordinates) writer.WriteStringValue(coordinate);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Fingerprint(System.Text.Encoding.UTF8.GetString(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }

    public static byte[] Fingerprint(string json)
    {
        using var document = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            var pending = new Stack<(JsonElement Element, string? Name, JsonValueKind End)>();
            pending.Push((document.RootElement, null, JsonValueKind.Undefined));
            while (pending.TryPop(out var item))
            {
                if (item.End == JsonValueKind.Object)
                {
                    writer.WriteEndObject();
                    continue;
                }
                if (item.End == JsonValueKind.Array)
                {
                    writer.WriteEndArray();
                    continue;
                }
                if (item.Name is not null) writer.WritePropertyName(item.Name);
                switch (item.Element.ValueKind)
                {
                    case JsonValueKind.Object:
                        writer.WriteStartObject();
                        pending.Push((default, null, JsonValueKind.Object));
                        foreach (var property in item.Element.EnumerateObject().OrderByDescending(p => p.Name, StringComparer.Ordinal))
                            pending.Push((property.Value, property.Name, JsonValueKind.Undefined));
                        break;
                    case JsonValueKind.Array:
                        writer.WriteStartArray();
                        pending.Push((default, null, JsonValueKind.Array));
                        foreach (var element in item.Element.EnumerateArray().Reverse())
                            pending.Push((element, null, JsonValueKind.Undefined));
                        break;
                    default:
                        item.Element.WriteTo(writer);
                        break;
                }
            }
        }
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}
