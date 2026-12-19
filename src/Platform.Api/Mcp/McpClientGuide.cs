namespace Platform.Api.Mcp;

/// <summary>Serves the repository's client guide from the published assembly, including Native AOT.</summary>
public static class McpClientGuide
{
    private static readonly string Template = Load();

    /// <summary>Resolves public endpoint links without depending on the process working directory.</summary>
    public static string Render(string publicBaseUrl) =>
        Template.Replace("{{baseUrl}}", publicBaseUrl.TrimEnd('/'), StringComparison.Ordinal);

    private static string Load()
    {
        using var stream = typeof(McpClientGuide).Assembly.GetManifestResourceStream("Platform.Api.McpGuide.md")
            ?? throw new InvalidOperationException("Embedded MCP guide is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
