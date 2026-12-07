using System.Text.Json;
using System.Text.Json.Nodes;
using EweWatch;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var builder = DistributedApplication.CreateBuilder(args);

// Required deployment parameters (defaults configured in appsettings.json)
var registryEndpoint = builder.AddParameter("registry-endpoint")
    .AsRequired()
    .WithDescription("Container registry host used by aspire publish and aspire do push (e.g. scr.sheepreaper.xyz).");
var registryRepository = builder.AddParameter("registry-repository")
    .AsRequired()
    .WithDescription("Container repository namespace under the registry host (e.g. ewe-watch).");
var stackNameParam = builder.AddParameter("stack-name")
    .AsRequired()
    .WithDescription("Docker Swarm stack name used for /mnt/swarm/config/{stackName} and /mnt/swarm/data/{stackName}.");
var publicHostnameParam = builder.AddParameter("public-hostname")
    .AsRequired()
    .WithDescription("Public HTTPS hostname routed through Cloudflare Tunnel (e.g. watch.sheepreaper.com).");

// Optional Swarm tuning parameters (never prompted during run or publish when omitted)
var otlpEndpointParam = builder.AddParameter("otlp-endpoint")
    .AsOptional()
    .WithDescription("Optional external OTLP gRPC endpoint (for example http://otel-collector:4317).");
var dbNodeConstraintParam = builder.AddParameter("db-node-constraint")
    .AsOptional()
    .WithDescription("Optional Docker Swarm placement constraint for postgres (for example node.labels.ewewatch.db == true).");
var trustedProxiesParam = builder.AddParameter("trusted-proxies")
    .AsOptional()
    .WithDescription("Comma-separated ingress/overlay proxy CIDRs for X-Forwarded-* headers (defaults to 10.0.0.0/8,172.16.0.0/12).");
var apiReplicasParam = builder.AddParameter("api-replicas")
    .AsOptional()
    .WithDescription("Number of Platform.Api replicas in Docker Swarm (defaults to 2).");
var cloudflaredReplicasParam = builder.AddParameter("cloudflared-replicas")
    .AsOptional()
    .WithDescription("Number of cloudflared tunnel replicas in Docker Swarm (defaults to 2).");
var targetPlatformParam = builder.AddParameter("target-platform")
    .AsOptional()
    .WithDescription("Container target platforms for build/push: all-linux (default: linux/amd64,linux/arm64), linux/amd64, or linux/arm64.");

var registry = builder.AddContainerRegistry("registry", registryEndpoint, registryRepository);

var memoryDefaults = new Dictionary<string, (string Limit, string Reservation)>
{
    ["postgres"] = ("512M", "128M"),
    ["migrations"] = ("512M", "128M"),
    ["keycloak"] = ("1G", "256M"),
    ["api"] = ("512M", "128M"),
    ["cloudflared"] = ("128M", "32M")
};
var memoryParameters = memoryDefaults.ToDictionary(
    entry => entry.Key,
    entry => (
        Limit: builder.AddParameter($"{entry.Key}-memory-limit").AsOptional()
            .WithDescription($"Swarm memory limit for {entry.Key} (defaults to {entry.Value.Limit})."),
        Reservation: builder.AddParameter($"{entry.Key}-memory-reservation").AsOptional()
            .WithDescription($"Swarm memory reservation for {entry.Key} (defaults to {entry.Value.Reservation}).")));

var compose = builder.AddDockerComposeEnvironment("compose")
    .WithDashboard(false);

var repoRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));
var realmPath = Path.Combine(repoRoot, "deploy", "keycloak", "ewe-watch-realm.json");

var postgres = builder.AddPostgres("postgres")
    .WithImage("postgres", "18-alpine")
    .WithDataVolume("ewewatch-pg-data");

var appDb = postgres.AddDatabase("ewewatch");

var keycloak = builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.5.0")
    .WithArgs("start-dev", "--import-realm")
    .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
    .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin-dev-only")
    .WithEnvironment("KC_HTTP_RELATIVE_PATH", "/auth")
    .WithBindMount(realmPath, "/opt/keycloak/data/import/ewe-watch-realm.json", isReadOnly: true)
    .WithHttpEndpoint(port: 8180, targetPort: 8080, name: "http")
    .WithHttpHealthCheck("/auth/realms/ewe-watch/.well-known/openid-configuration");

var migrations = builder.AddDotnetProject("migrations", "../Platform.Migrations/Platform.Migrations.csproj")
    .WithReference(appDb)
    .WaitFor(appDb)
    .WithContainerRegistry(registry)
    .WithRemoteImageTag("latest")
    .PublishAsDockerFile(c => c
        .WithDockerfileBaseImage(
            buildImage: "mcr.microsoft.com/dotnet/sdk:11.0-aot",
            runtimeImage: "mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled-extra")
        .WithDockerfileFactory(repoRoot, ctx => BuildNativeAotDockerfile(
            ctx,
            "src/Platform.Migrations/Platform.Migrations.csproj",
            "Platform.Migrations",
            exposePort: false)))
    .WithContainerBuildOptions(ctx => ctx.TargetPlatform = ResolveTargetPlatform(builder.Configuration[$"Parameters:{targetPlatformParam.Resource.Name}"]));

var api = builder.AddDotnetProject("api", "../Platform.Api/Platform.Api.csproj")
    .WithReference(appDb)
    .WaitForCompletion(migrations)
    .WaitFor(keycloak)
    .WithHttpEndpoint(port: 8080, targetPort: 8080, name: "http", isProxied: false)
    .WithEnvironment("Auth__PublicBaseUrl", "http://localhost:8080")
    .WithEnvironment("Auth__Issuer", "http://localhost:8180/auth/realms/ewe-watch")
    .WithEnvironment("Auth__KeycloakInternalBaseUrl", ReferenceExpression.Create($"{keycloak.GetEndpoint("http")}/auth"))
    .WithExternalHttpEndpoints()
    .WithContainerRegistry(registry)
    .WithRemoteImageTag("latest")
    .PublishAsDockerFile(c => c
        .WithDockerfileBaseImage(
            buildImage: "mcr.microsoft.com/dotnet/sdk:11.0-aot",
            runtimeImage: "mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled-extra")
        .WithDockerfileFactory(repoRoot, ctx => BuildNativeAotDockerfile(
            ctx,
            "src/Platform.Api/Platform.Api.csproj",
            "Platform.Api",
            exposePort: true)))
    .WithContainerBuildOptions(ctx => ctx.TargetPlatform = ResolveTargetPlatform(builder.Configuration[$"Parameters:{targetPlatformParam.Resource.Name}"]));

if (builder.ExecutionContext.IsRunMode)
{
    api.WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
       .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
       .WithEnvironment("EWEWATCH_DEV_BOOTSTRAP_OPERATOR", "true")
       .WithEnvironment("EWEWATCH_DEV_OPERATOR_USERNAME", "operator")
       .WithEnvironment("EWEWATCH_DEV_OPERATOR_PASSWORD", "operator-dev-only")
       .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
       .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin-dev-only")
       .WithEnvironment("Auth__OperatorClientSecret", "operator-client-dev-secret");
}

if (builder.ExecutionContext.IsPublishMode)
{
    var cloudflared = builder.AddContainer("cloudflared", "cloudflare/cloudflared", "latest")
        .WithArgs("tunnel", "--no-autoupdate", "run");

    // Pre-resolved parameter snapshot helpers (read configuration first, fallback cleanly)
    string GetRequiredParam(IResourceBuilder<ParameterResource> p)
    {
        var cfgVal = builder.Configuration[$"Parameters:{p.Resource.Name}"];
        if (!string.IsNullOrWhiteSpace(cfgVal)) return cfgVal.Trim();
        return p.Resource.GetValueAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"Missing required parameter '{p.Resource.Name}'.");
    }

    string? GetOptionalParam(IResourceBuilder<ParameterResource> p)
    {
        var cfgVal = builder.Configuration[$"Parameters:{p.Resource.Name}"];
        if (!string.IsNullOrWhiteSpace(cfgVal)) return cfgVal.Trim();
        return null;
    }

    int ParsePositiveInt(string? raw, int fallback) =>
        int.TryParse(raw, out var val) && val > 0 ? val : fallback;

    Resources SwarmMemory(string serviceName)
    {
        var parameters = memoryParameters[serviceName];
        var defaults = memoryDefaults[serviceName];
        return new Resources
        {
            Limits = new ResourceSpec { Memory = GetOptionalParam(parameters.Limit) ?? defaults.Limit },
            Reservations = new ResourceSpec { Memory = GetOptionalParam(parameters.Reservation) ?? defaults.Reservation }
        };
    }

    postgres.PublishAsDockerComposeService((_, service) =>
    {
        var stackName = GetRequiredParam(stackNameParam);
        var configRoot = $"/mnt/swarm/config/{stackName}";
        var dataRoot = $"/mnt/swarm/data/{stackName}";
        var dbConstraint = GetOptionalParam(dbNodeConstraintParam);

        ResetForSwarm(service, "backend_net");
        service.Image = "docker.io/postgres:18-alpine";
        service.Environment["POSTGRES_USER"] = "postgres";
        service.Environment["POSTGRES_DB"] = "postgres";
        service.Environment["POSTGRES_PASSWORD_FILE"] = "/run/secrets/db_postgres_superuser_password";
        service.Environment["POSTGRES_HOST_AUTH_METHOD"] = "scram-sha-256";
        service.Environment["POSTGRES_INITDB_ARGS"] = "--auth-host=scram-sha-256 --auth-local=scram-sha-256";

        AddBindMount(service, $"{dataRoot}/postgres", "/var/lib/postgresql", readOnly: false);
        AddBindMount(service, $"{configRoot}/postgres/init-dbs.sh", "/docker-entrypoint-initdb.d/01-init-dbs.sh", readOnly: true);
        AddSecretMount(service, configRoot, "db_postgres_superuser_password");
        AddSecretMount(service, configRoot, "db_app_password");
        AddSecretMount(service, configRoot, "db_keycloak_password");

        service.Healthcheck = new Healthcheck
        {
            Test = ["CMD-SHELL", "pg_isready -U postgres"],
            Interval = "10s",
            Timeout = "5s",
            Retries = 5,
            StartPeriod = "60s"
        };

        service.Deploy = new Deploy
        {
            Replicas = 1,
            Resources = SwarmMemory("postgres"),
            RestartPolicy = new RestartPolicy { Condition = "on-failure" },
            Placement = string.IsNullOrWhiteSpace(dbConstraint)
                ? null
                : new Placement { Constraints = [dbConstraint] }
        };
    });

    migrations.PublishAsDockerComposeService((_, service) =>
    {
        var regHost = GetRequiredParam(registryEndpoint).TrimEnd('/');
        var regRepo = GetRequiredParam(registryRepository).Trim('/');
        var stackName = GetRequiredParam(stackNameParam);
        var configRoot = $"/mnt/swarm/config/{stackName}";
        var otlpEndpoint = GetOptionalParam(otlpEndpointParam);

        ResetForSwarm(service, "backend_net");
        service.Image = $"{regHost}/{regRepo}/migrations:latest";
        service.Environment["ConnectionStrings__ewewatch"] = "Host=postgres;Port=5432;Database=ewewatch;Username=ewewatch_app";
        service.Environment["EWEWATCH_DB_PASSWORD_FILE"] = "/run/secrets/db_app_password";
        service.Environment["EWEWATCH_MIGRATION_MAX_ATTEMPTS"] = "30";
        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            service.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint;
            service.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc";
            service.Environment["OTEL_SERVICE_NAME"] = "migrations";
        }

        AddSecretMount(service, configRoot, "db_app_password");

        service.Deploy = new Deploy
        {
            Replicas = 1,
            Resources = SwarmMemory("migrations"),
            RestartPolicy = new RestartPolicy
            {
                Condition = "on-failure",
                Delay = "5s",
                MaxAttempts = 10
            }
        };
    });

    keycloak.PublishAsDockerComposeService((_, service) =>
    {
        var stackName = GetRequiredParam(stackNameParam);
        var publicHostname = GetRequiredParam(publicHostnameParam);
        var configRoot = $"/mnt/swarm/config/{stackName}";

        ResetForSwarm(service, "ingress_net", "backend_net");
        service.Image = "quay.io/keycloak/keycloak:26.5.0";
        service.Entrypoint = ["/bin/sh", "/opt/keycloak/entrypoint-wrapper.sh"];
        service.Command = ["start", "--import-realm"];
        service.Environment["KC_DB"] = "postgres";
        service.Environment["KC_DB_URL"] = "jdbc:postgresql://postgres:5432/keycloak";
        service.Environment["KC_DB_USERNAME"] = "keycloak_app";
        service.Environment["KC_BOOTSTRAP_ADMIN_USERNAME"] = "bootstrap-admin";
        service.Environment["KC_HTTP_ENABLED"] = "true";
        service.Environment["KC_HTTP_RELATIVE_PATH"] = "/auth";
        service.Environment["KC_PROXY_HEADERS"] = "xforwarded";
        service.Environment["KC_HOSTNAME"] = $"https://{publicHostname}/auth";
        service.Environment["KC_HOSTNAME_STRICT"] = "true";
        service.Environment["KC_HEALTH_ENABLED"] = "true";

        AddBindMount(service, $"{configRoot}/keycloak/ewe-watch-realm.json", "/opt/keycloak/data/import/ewe-watch-realm.json", readOnly: true);
        AddBindMount(service, $"{configRoot}/keycloak/entrypoint-wrapper.sh", "/opt/keycloak/entrypoint-wrapper.sh", readOnly: true);
        AddSecretMount(service, configRoot, "db_keycloak_password");
        AddSecretMount(service, configRoot, "kc_bootstrap_admin_password");

        service.Healthcheck = new Healthcheck
        {
            Test = ["CMD-SHELL", "exec 3<>/dev/tcp/127.0.0.1/9000 && printf 'GET /auth/health/ready HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && grep -q '200 OK' <&3"],
            Interval = "15s",
            Timeout = "10s",
            Retries = 10,
            StartPeriod = "5m"
        };

        service.Deploy = new Deploy
        {
            Replicas = 1,
            Resources = SwarmMemory("keycloak"),
            RestartPolicy = new RestartPolicy
            {
                Condition = "on-failure",
                Delay = "30s"
            }
        };
    });

    api.PublishAsDockerComposeService((_, service) =>
    {
        var regHost = GetRequiredParam(registryEndpoint).TrimEnd('/');
        var regRepo = GetRequiredParam(registryRepository).Trim('/');
        var stackName = GetRequiredParam(stackNameParam);
        var publicHostname = GetRequiredParam(publicHostnameParam);
        var configRoot = $"/mnt/swarm/config/{stackName}";
        var dataRoot = $"/mnt/swarm/data/{stackName}";
        var trustedProxies = GetOptionalParam(trustedProxiesParam) ?? "10.0.0.0/8,172.16.0.0/12";
        var otlpEndpoint = GetOptionalParam(otlpEndpointParam);
        var apiReplicas = ParsePositiveInt(GetOptionalParam(apiReplicasParam), 2);

        ResetForSwarm(service, "ingress_net", "backend_net");
        service.Image = $"{regHost}/{regRepo}/api:latest";
        service.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        service.Environment["Auth__PublicBaseUrl"] = $"https://{publicHostname}";
        service.Environment["Auth__Issuer"] = $"https://{publicHostname}/auth/realms/ewe-watch";
        service.Environment["Auth__KeycloakInternalBaseUrl"] = "http://keycloak:8080/auth";
        service.Environment["Auth__RequireHttpsMetadata"] = "true";
        service.Environment["Communications__AllowMessageDeletion"] = "false";
        service.Environment["ForwardedHeaders__KnownProxies"] = trustedProxies;
        service.Environment["ConnectionStrings__ewewatch"] = "Host=postgres;Port=5432;Database=ewewatch;Username=ewewatch_app";
        service.Environment["EWEWATCH_DB_PASSWORD_FILE"] = "/run/secrets/db_app_password";
        service.Environment["Auth__OperatorClientSecretFile"] = "/run/secrets/operator_client_secret";
        service.Environment["DataProtection__KeysPath"] = "/var/lib/ewewatch/dataprotection";

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            service.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint;
            service.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc";
            service.Environment["OTEL_SERVICE_NAME"] = "api";
        }

        AddBindMount(service, $"{dataRoot}/dataprotection", "/var/lib/ewewatch/dataprotection", readOnly: false);
        AddSecretMount(service, configRoot, "db_app_password");
        AddSecretMount(service, configRoot, "operator_client_secret");

        service.Healthcheck = new Healthcheck
        {
            Test = ["CMD", "./Platform.Api", "--healthcheck"],
            Interval = "15s",
            Timeout = "10s",
            Retries = 5,
            StartPeriod = "5m"
        };

        service.Deploy = new Deploy
        {
            Replicas = apiReplicas,
            Resources = SwarmMemory("api"),
            UpdateConfig = new UpdateConfig
            {
                Parallelism = 1,
                Delay = "10s",
                Order = "start-first",
                FailureAction = "rollback"
            },
            RestartPolicy = new RestartPolicy
            {
                Condition = "on-failure",
                Delay = "15s"
            }
        };
    });

    cloudflared.PublishAsDockerComposeService((_, service) =>
    {
        var stackName = GetRequiredParam(stackNameParam);
        var configRoot = $"/mnt/swarm/config/{stackName}";
        var cloudflaredReplicas = ParsePositiveInt(GetOptionalParam(cloudflaredReplicasParam), 2);

        ResetForSwarm(service, "ingress_net");
        service.Image = "cloudflare/cloudflared:latest";
        service.Command = ["tunnel", "--no-autoupdate", "run"];
        service.Environment["TUNNEL_TOKEN_FILE"] = "/run/secrets/cloudflared_token";

        AddSecretMount(service, configRoot, "cloudflared_token");

        service.Deploy = new Deploy
        {
            Replicas = cloudflaredReplicas,
            Resources = SwarmMemory("cloudflared"),
            UpdateConfig = new UpdateConfig
            {
                Parallelism = 1,
                Delay = "10s",
                Order = "start-first"
            },
            RestartPolicy = new RestartPolicy
            {
                Condition = "on-failure",
                Delay = "5s"
            }
        };
    });

    compose.ConfigureEnvFile(env => env.Clear());

    compose.ConfigureComposeFile(file =>
    {
        file.Volumes.Clear();
        file.Networks.Clear();
        file.AddNetwork(new Network
        {
            Name = "ingress_net",
            Driver = "overlay",
            Attachable = false
        });
        file.AddNetwork(new Network
        {
            Name = "backend_net",
            Driver = "overlay",
            Internal = true
        });
    });

    builder.Pipeline.AddStep(new PipelineStep
    {
        Name = "prepare-swarm-bundle",
        Description = "Finalizes self-contained Docker Swarm compose.yml, scripts, realm JSON, and secret checklist.",
        DependsOnSteps = ["publish-compose"],
        RequiredBySteps = [WellKnownPipelineSteps.Publish],
        Action = async stepCtx =>
        {
            var outputPath = stepCtx.Services.GetRequiredService<IOptions<PipelineOptions>>().Value.OutputPath;
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new InvalidOperationException("PipelineOptions.OutputPath is not configured.");
            }

            var stackName = GetRequiredParam(stackNameParam);
            var publicHostname = GetRequiredParam(publicHostnameParam);

            var metadata = JsonNode.Parse(await File.ReadAllTextAsync(
                Path.Combine(repoRoot, "server.template.json"), stepCtx.CancellationToken))!.AsObject();
            metadata["$schema"] = "https://static.modelcontextprotocol.io/schemas/2025-12-11/server.schema.json";
            metadata["version"] = BuildIdentity.Version;
            await File.WriteAllTextAsync(Path.Combine(outputPath, "server.json"),
                metadata.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), stepCtx.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(outputPath, "build-identity.json"),
                JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["version"] = BuildIdentity.Version,
                    ["revision"] = BuildIdentity.Revision
                }), stepCtx.CancellationToken);

            var composeYamlSrc = Path.Combine(outputPath, "docker-compose.yaml");
            var composeYmlDst = Path.Combine(outputPath, "compose.yml");
            if (File.Exists(composeYamlSrc))
            {
                var yaml = await File.ReadAllTextAsync(composeYamlSrc, stepCtx.CancellationToken);
                await File.WriteAllTextAsync(composeYmlDst, yaml.Replace("\r\n", "\n"), new System.Text.UTF8Encoding(false), stepCtx.CancellationToken);
                File.Delete(composeYamlSrc);
            }

            var dotEnvPath = Path.Combine(outputPath, ".env");
            if (File.Exists(dotEnvPath))
            {
                File.Delete(dotEnvPath);
            }

            // Copy shell scripts with Unix LF line endings
            var pgDir = Path.Combine(outputPath, "postgres");
            Directory.CreateDirectory(pgDir);
            await CopyUnixLfAsync(
                Path.Combine(repoRoot, "deploy", "postgres", "init-dbs.sh"),
                Path.Combine(pgDir, "init-dbs.sh"),
                stepCtx.CancellationToken);

            var kcDir = Path.Combine(outputPath, "keycloak");
            Directory.CreateDirectory(kcDir);
            await CopyUnixLfAsync(
                Path.Combine(repoRoot, "deploy", "keycloak", "entrypoint-wrapper.sh"),
                Path.Combine(kcDir, "entrypoint-wrapper.sh"),
                stepCtx.CancellationToken);

            // Render production Keycloak realm JSON with public hostname redirect URI
            var realmRaw = await File.ReadAllTextAsync(realmPath, stepCtx.CancellationToken);
            var realmNode = JsonNode.Parse(realmRaw)?.AsObject()
                ?? throw new InvalidOperationException("Invalid keycloak realm JSON.");
            var clients = realmNode["clients"]?.AsArray()
                ?? throw new InvalidOperationException("Missing clients array in keycloak realm JSON.");
            foreach (var client in clients)
            {
                if (string.Equals(client?["clientId"]?.GetValue<string>(), "ewe-watch-operator", StringComparison.Ordinal))
                {
                    client!.AsObject()["redirectUris"] = new JsonArray($"https://{publicHostname}/admin/callback");
                }
            }

            var renderedRealm = realmNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(
                Path.Combine(kcDir, "ewe-watch-realm.json"),
                renderedRealm.Replace("\r\n", "\n"),
                new System.Text.UTF8Encoding(false),
                stepCtx.CancellationToken);

            // Emit host secrets and permissions checklist matching /mnt/swarm/config/{stackName}
            var secretsDir = Path.Combine(outputPath, "secrets");
            Directory.CreateDirectory(secretsDir);
            var readme = $"""
                # Required Swarm Host Layout for Stack `{stackName}`

                Copy the contents of this published bundle into `/mnt/swarm/config/{stackName}/`,
                create persistent data directories under `/mnt/swarm/data/{stackName}/`, and create the
                6 secret files below before deploying `compose.yml` via Portainer or `docker stack deploy`.

                ## 1. Host Directories & Permissions
                ```bash
                mkdir -p /mnt/swarm/config/{stackName}/secrets /mnt/swarm/data/{stackName}/postgres /mnt/swarm/data/{stackName}/dataprotection
                chmod +x /mnt/swarm/config/{stackName}/postgres/init-dbs.sh /mnt/swarm/config/{stackName}/keycloak/entrypoint-wrapper.sh
                # postgres:18-alpine runs as UID/GID 70; Platform.Api runs as $APP_UID (1654)
                chown -R 70:70 /mnt/swarm/data/{stackName}/postgres && chmod 700 /mnt/swarm/data/{stackName}/postgres
                chown -R 1654:1654 /mnt/swarm/data/{stackName}/dataprotection && chmod 700 /mnt/swarm/data/{stackName}/dataprotection
                ```

                ## 2. Secret Files under `/mnt/swarm/config/{stackName}/secrets/`
                Create these 6 single-line secret files with no trailing newline (`printf '%s' '...' > file`):
                - `db_postgres_superuser_password` — PostgreSQL superuser (`postgres`) password
                - `db_app_password` — PostgreSQL password for `ewewatch_app`
                - `db_keycloak_password` — PostgreSQL password for `keycloak_app`
                - `kc_bootstrap_admin_password` — Initial Keycloak `bootstrap-admin` password
                - `operator_client_secret` — Secret configured on Keycloak `ewe-watch-operator` client
                - `cloudflared_token` — Remotely-managed Cloudflare Tunnel token for `{publicHostname}`

                Containers run as non-root UIDs (`postgres=70`, `keycloak=1000`, `api/migrations=1654`, `cloudflared=65532`),
                so bind-mounted secrets owned by `root:root` with mode `600` will fail with permission denied.
                Apply least-privilege per-container ownership and read-only modes:
                ```bash
                chown 70:70 /mnt/swarm/config/{stackName}/secrets/db_postgres_superuser_password && chmod 400 /mnt/swarm/config/{stackName}/secrets/db_postgres_superuser_password
                chown 1654:70 /mnt/swarm/config/{stackName}/secrets/db_app_password && chmod 440 /mnt/swarm/config/{stackName}/secrets/db_app_password
                chown 1000:70 /mnt/swarm/config/{stackName}/secrets/db_keycloak_password && chmod 440 /mnt/swarm/config/{stackName}/secrets/db_keycloak_password
                chown 1000:1000 /mnt/swarm/config/{stackName}/secrets/kc_bootstrap_admin_password && chmod 400 /mnt/swarm/config/{stackName}/secrets/kc_bootstrap_admin_password
                chown 1654:1654 /mnt/swarm/config/{stackName}/secrets/operator_client_secret && chmod 400 /mnt/swarm/config/{stackName}/secrets/operator_client_secret
                chown 65532:65532 /mnt/swarm/config/{stackName}/secrets/cloudflared_token && chmod 400 /mnt/swarm/config/{stackName}/secrets/cloudflared_token
                ```

                ## 3. Remotely-Managed Cloudflare Tunnel Routes (`{publicHostname}`)
                Configure these public hostname ingress rules in the Cloudflare Zero Trust Dashboard (in order):
                1. `{publicHostname}` with path `^/auth(/.*)?$` (or `/auth*`) -> `http://keycloak:8080`
                2. `{publicHostname}` (catch-all path) -> `http://api:8080`
                """;
            await File.WriteAllTextAsync(
                Path.Combine(secretsDir, "README.md"),
                readme.Replace("\r\n", "\n"),
                new System.Text.UTF8Encoding(false),
                stepCtx.CancellationToken);
        }
    });
}

builder.Build().Run();

static ContainerTargetPlatform ResolveTargetPlatform(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw))
    {
        return ContainerTargetPlatform.AllLinux;
    }

    return raw.Trim().ToLowerInvariant() switch
    {
        "all-linux" or "linux/amd64,linux/arm64" => ContainerTargetPlatform.AllLinux,
        "linux/amd64" or "amd64" => ContainerTargetPlatform.LinuxAmd64,
        "linux/arm64" or "arm64" => ContainerTargetPlatform.LinuxArm64,
        _ => throw new InvalidOperationException(
            $"Unsupported target-platform '{raw}'. Use 'all-linux' (default), 'linux/amd64', or 'linux/arm64'.")
    };
}

static void ResetForSwarm(Service service, params string[] networkNames)
{
    service.DependsOn.Clear();
    service.Expose.Clear();
    service.Ports.Clear();
    service.Volumes.Clear();
    service.Environment.Clear();
    service.Networks.Clear();
    service.Restart = null;
    foreach (var net in networkNames)
    {
        service.Networks.Add(net);
    }
}

static void AddBindMount(Service service, string source, string target, bool readOnly) =>
    service.Volumes.Add(new Volume
    {
        Name = target,
        Type = "bind",
        Source = source,
        Target = target,
        ReadOnly = readOnly
    });

static void AddSecretMount(Service service, string configRoot, string secretName) =>
    AddBindMount(service, $"{configRoot}/secrets/{secretName}", $"/run/secrets/{secretName}", readOnly: true);

static async Task CopyUnixLfAsync(string sourcePath, string destinationPath, CancellationToken ct)
{
    var content = await File.ReadAllTextAsync(sourcePath, ct);
    await File.WriteAllTextAsync(
        destinationPath,
        content.Replace("\r\n", "\n"),
        new System.Text.UTF8Encoding(false),
        ct);
}

static string BuildNativeAotDockerfile(
    DockerfileFactoryContext ctx,
    string projectPath,
    string assemblyName,
    bool exposePort)
{
    var baseAnnotation = ctx.Resource.Annotations.OfType<DockerfileBaseImageAnnotation>().LastOrDefault();
    var runtimeImage = baseAnnotation?.RuntimeImage ?? "mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled-extra";
    var isAlpine = runtimeImage.Contains("alpine", StringComparison.OrdinalIgnoreCase);
    var buildImage = baseAnnotation?.BuildImage
        ?? (isAlpine ? "mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot" : "mcr.microsoft.com/dotnet/sdk:11.0-aot");

    var exposeBlock = exposePort
        ? "ENV ASPNETCORE_URLS=http://+:8080\nEXPOSE 8080\n"
        : string.Empty;

    return $"""
        FROM {buildImage} AS build
        WORKDIR /src

        COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props EweWatch.slnx ./
        COPY src/Platform.Contracts/Platform.Contracts.csproj src/Platform.Contracts/
        COPY src/Platform.Core/Platform.Core.csproj src/Platform.Core/
        COPY src/Platform.Postgres/Platform.Postgres.csproj src/Platform.Postgres/
        COPY src/Platform.Migrations/Platform.Migrations.csproj src/Platform.Migrations/
        COPY src/Platform.ServiceDefaults/Platform.ServiceDefaults.csproj src/Platform.ServiceDefaults/
        COPY src/Platform.Api/Platform.Api.csproj src/Platform.Api/

        RUN dotnet restore {projectPath}

        COPY src/ src/

        ARG MINVER_VERSION={BuildIdentity.Version}
        ARG BUILD_REVISION={BuildIdentity.Revision}
        RUN dotnet publish {projectPath} -c Release --no-restore -o /app/publish \
            -p:MinVerVersionOverride=$MINVER_VERSION -p:SourceRevisionId=$BUILD_REVISION

        FROM {runtimeImage} AS runtime
        USER $APP_UID
        WORKDIR /app
        COPY --from=build /app/publish .
        {exposeBlock}ENTRYPOINT ["./{assemblyName}"]
        """;
}
