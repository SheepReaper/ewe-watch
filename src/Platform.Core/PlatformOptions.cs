namespace Platform.Core;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string PublicBaseUrl { get; set; } = "http://localhost:8080";
    public string Issuer { get; set; } = "http://localhost:8180/auth/realms/ewe-watch";
    public string KeycloakInternalBaseUrl { get; set; } = "http://localhost:8180/auth";
    public string Realm { get; set; } = "ewe-watch";
    public string AgentAudience { get; set; } = "ewe-watch-api";
    public string OperatorClientId { get; set; } = "ewe-watch-operator";
    public string OperatorClientSecret { get; set; } = string.Empty;
    public string OperatorAudience { get; set; } = "ewe-watch-admin";
    public string OperatorRole { get; set; } = "operator";
    public bool RequireHttpsMetadata { get; set; } = false;
    public int JwksCacheMinutes { get; set; } = 15;
    public bool EnableDPoP { get; set; } = true;
}

public sealed class GraphBudgetOptions
{
    public const string SectionName = "GraphBudget";

    public int DefaultDepth { get; set; } = 3;
    public int MaxDepth { get; set; } = 6;
    public int DefaultMaxNodes { get; set; } = 100;
    public int MaxAllowedNodes { get; set; } = 500;
    public int DefaultMaxEdges { get; set; } = 250;
    public int MaxAllowedEdges { get; set; } = 1000;
    public int DefaultMaxFanOut { get; set; } = 25;
    public int MaxAllowedFanOut { get; set; } = 100;
    public int StatementTimeoutMs { get; set; } = 2000;
}

public sealed class QuotaOptions
{
    public const string SectionName = "Quotas";

    public int WindowSeconds { get; set; } = 60;
    public long GlobalRequestsPerWindow { get; set; } = 2000;
    public long AgentReadsPerWindow { get; set; } = 180;
    public long AgentWritesPerWindow { get; set; } = 45;
    public long AgentGraphWorkUnitsPerWindow { get; set; } = 400;
    public long AgentMessagePollsPerWindow { get; set; } = 120;
    public long AgentMissionCreatesPerWindow { get; set; } = 5;
    public long RegistrationPerWindow { get; set; } = 20;
}

public sealed class CommunicationsOptions
{
    public const string SectionName = "Communications";

    public bool AllowMessageDeletion { get; set; } = false;
    public int DefaultPageSize { get; set; } = 50;
    public int MaxPageSize { get; set; } = 100;
}
