using System.Reflection;

namespace EweWatch;

internal static class BuildIdentity
{
    private static readonly Dictionary<string, string?> Metadata = typeof(BuildIdentity).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .ToDictionary(attribute => attribute.Key, attribute => attribute.Value);

    public static string Version { get; } = Required("BuildVersion");
    public static string Revision { get; } = Required("SourceRevisionId");

    private static string Required(string key) =>
        Metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Required assembly metadata '{key}' is missing.");
}
