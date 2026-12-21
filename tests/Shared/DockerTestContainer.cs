using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

using Npgsql;

namespace Platform.Tests.Shared;

public sealed class DockerTestContainer : IAsyncDisposable
{
    private readonly string _image;
    private readonly string[] _createArguments;
    private readonly string[] _command;
    private readonly int _containerPort;
    private readonly string? _databasePassword;
    private string? _id;
    private int _hostPort;

    private DockerTestContainer(string image, string[] createArguments, string[] command, int containerPort, string? databasePassword = null)
    {
        _image = image;
        _createArguments = createArguments;
        _command = command;
        _containerPort = containerPort;
        _databasePassword = databasePassword;
    }

    public string Hostname => "127.0.0.1";

    public static DockerTestContainer PostgreSql(string password, int? hostPort = null) =>
        new("postgres:18-alpine",
        [
            "--publish", $"127.0.0.1:{hostPort?.ToString() ?? ""}:5432",
            "--env", "POSTGRES_DB=ewewatch",
            "--env", "POSTGRES_USER=postgres",
            "--env", $"POSTGRES_PASSWORD={password}"
        ], [], 5432, password);

    public static DockerTestContainer Keycloak(string realmPath) =>
        new("quay.io/keycloak/keycloak:26.5.0",
        [
            "--publish", "127.0.0.1::8080",
            "--env", "KC_BOOTSTRAP_ADMIN_USERNAME=admin",
            "--env", "KC_BOOTSTRAP_ADMIN_PASSWORD=admin",
            "--env", "KC_HTTP_RELATIVE_PATH=/auth",
            "--mount", $"type=bind,source={realmPath},target=/opt/keycloak/data/import/ewe-watch-realm.json,readonly"
        ], ["start-dev", "--import-realm"], 8080);

    public int GetMappedPublicPort(int containerPort) =>
        containerPort == _containerPort && _hostPort != 0
            ? _hostPort
            : throw new InvalidOperationException("The container port is unavailable.");

    public string GetConnectionString()
    {
        if (_databasePassword is null)
            throw new InvalidOperationException("The container is not PostgreSQL.");
        return new NpgsqlConnectionStringBuilder
        {
            Host = Hostname,
            Port = GetMappedPublicPort(5432),
            Database = "ewewatch",
            Username = "postgres",
            Password = _databasePassword
        }.ConnectionString;
    }

    public async Task StartAsync()
    {
        var created = false;
        if (_id is null)
        {
            var args = new List<string>
            {
                "create",
                "--label", "com.ewewatch.test-container=true",
                "--label", $"com.ewewatch.test-process={Environment.ProcessId}"
            };
            args.AddRange(_createArguments);
            args.Add(_image);
            args.AddRange(_command);
            _id = await DockerAsync(args);
            created = true;
        }

        try
        {
            await DockerAsync(["start", _id]);
            var binding = await DockerAsync(["port", _id, $"{_containerPort}/tcp"]);
            _hostPort = int.Parse(binding[(binding.LastIndexOf(':') + 1)..]);
            await WaitUntilReadyAsync();
        }
        catch (Exception startupError) when (created)
        {
            try
            {
                await DisposeAsync();
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Container startup and cleanup both failed.", startupError, cleanupError);
            }
            throw;
        }
    }

    public async Task StopAsync()
    {
        if (_id is null) throw new InvalidOperationException("The container has not been created.");
        await DockerAsync(["stop", "--time", "2", _id]);
    }

    private async Task WaitUntilReadyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try
            {
                if (_databasePassword is not null)
                {
                    var connectionString = new NpgsqlConnectionStringBuilder(GetConnectionString())
                    {
                        Pooling = false,
                        Timeout = 2
                    };
                    await using var connection = new NpgsqlConnection(connectionString.ConnectionString);
                    await connection.OpenAsync(timeout.Token);
                    await using var command = new NpgsqlCommand("SELECT 1", connection);
                    await command.ExecuteScalarAsync(timeout.Token);
                    return;
                }

                using var response = await client.GetAsync(
                    $"http://{Hostname}:{_hostPort}/auth/realms/ewe-watch/.well-known/openid-configuration",
                    timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (Exception ex) when (ex is NpgsqlException or SocketException or HttpRequestException or TaskCanceledException && !timeout.IsCancellationRequested)
            {
            }
            await Task.Delay(500, timeout.Token);
        }
    }

    private static async Task<string> DockerAsync(IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Docker.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Docker failed with exit code {process.ExitCode}: {error.Trim()}");
        return output.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        if (_id is not null)
        {
            await DockerAsync(["rm", "--force", _id]);
            _id = null;
        }
    }
}
