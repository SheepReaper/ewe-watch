"""Benchmark mission reads and writes against disposable local services."""

import argparse
import concurrent.futures
import json
import os
import socket
import statistics
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
API_DLL = ROOT / "src" / "Platform.Api" / "bin" / "Release" / "net11.0" / "Platform.Api.dll"
MIGRATIONS_DLL = ROOT / "src" / "Platform.Migrations" / "bin" / "Release" / "net11.0" / "Platform.Migrations.dll"
REALM = ROOT / "deploy" / "keycloak" / "ewe-watch-realm.json"


def command(*args, env=None, input_text=None):
    return subprocess.run(
        args, cwd=ROOT, env=env, input=input_text, text=True,
        check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    ).stdout.strip()


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def request(url, method="GET", body=None, headers=None):
    req = urllib.request.Request(url, data=body, method=method, headers=headers or {})
    start = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=30) as response:
            response.read()
            return response.status, (time.perf_counter() - start) * 1000, response.headers.get("X-EweWatch-Benchmark-Cache") == "hit"
    except urllib.error.HTTPError as error:
        error.read()
        return error.code, (time.perf_counter() - start) * 1000, False


def request_json(url, payload, headers=None):
    request_headers = {"Content-Type": "application/json"}
    request_headers.update(headers or {})
    req = urllib.request.Request(
        url, data=json.dumps(payload).encode(), method="POST", headers=request_headers,
    )
    with urllib.request.urlopen(req, timeout=30) as response:
        return json.load(response)


def wait_until_ready(url, process=None):
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        if process and process.poll() is not None:
            raise RuntimeError(f"API process exited with status {process.returncode}")
        try:
            status, _, _ = request(url)
            if status == 200:
                return
        except (OSError, urllib.error.URLError):
            pass
        time.sleep(1)
    raise TimeoutError(f"Service did not become ready: {url}")


def docker_port(container_id, port):
    return int(command("docker", "port", container_id, f"{port}/tcp").rsplit(":", 1)[1])


def psql(container_id, sql):
    return command(
        "docker", "exec", "-i", container_id, "psql", "-U", "postgres", "-d",
        "ewewatch", "-v", "ON_ERROR_STOP=1", "-t", "-A", input_text=sql,
    )


def percentile(values, percentile_value):
    return sorted(values)[max(0, (len(values) * percentile_value + 99) // 100 - 1)]


def workload(base_urls, token, count, concurrency, scenario):
    requests = list(range(count))

    def run(index):
        base_url = base_urls[(index + index // 10) % len(base_urls)]
        if scenario == "mixed" and index % 10 == 0:
            headers = {
                "Authorization": f"Bearer {token}",
                "Content-Type": "application/json",
                "Idempotency-Key": str(uuid.uuid4()),
            }
            payload = {
                "title": f"Benchmark Run {uuid.uuid4()}",
                "statement": "Benchmark statement",
                "scope": "Benchmark scope",
                "boundaries": "Benchmark boundaries",
                "evidenceExpectations": "Benchmark evidence",
            }
            status, duration, hit = request(
                f"{base_url}/api/v1/missions", "POST",
                json.dumps(payload).encode(), headers,
            )
            return status, duration, 201, hit
        query = "" if scenario == "hot" else f"&q=Benchmark%20Seed%20{index % 1000 + 1}"
        status, duration, hit = request(
            f"{base_url}/api/v1/missions?limit=20{query}",
            headers={"Host": "benchmark.local"},
        )
        return status, duration, 200, hit

    start = time.perf_counter()
    with concurrent.futures.ThreadPoolExecutor(max_workers=concurrency) as executor:
        results = list(executor.map(run, requests))
    elapsed = time.perf_counter() - start
    failures = [status for status, _, expected, _ in results if status != expected]
    durations = [duration for _, duration, _, _ in results]
    reads = sum(1 for _, _, expected, _ in results if expected == 200)
    hits = sum(1 for _, _, _, hit in results if hit)
    return {
        "scenario": scenario,
        "requests": count,
        "concurrency": concurrency,
        "requests_per_second": round(count / elapsed, 2),
        "p50_ms": round(statistics.median(durations), 2),
        "p95_ms": round(percentile(durations, 95), 2),
        "p99_ms": round(percentile(durations, 99), 2),
        "errors": len(failures),
        "error_rate_percent": round(len(failures) * 100 / count, 2),
        "unexpected_statuses": sorted(set(failures)),
        "read_requests": reads,
        "cache_hits": hits,
        "cache_hit_rate_percent": round(hits * 100 / reads, 2) if reads else 0,
    }


def resource_usage(processes, postgres):
    pids = ",".join(str(process.pid) for process in processes)
    memory = command(
        "powershell", "-NoProfile", "-Command",
        f"Get-Process -Id {pids} | Select-Object Id,WorkingSet64 | ConvertTo-Json -Compress",
    )
    return {
        "api_working_set": json.loads(memory),
        "postgres_memory": command(
            "docker", "stats", "--no-stream", "--format", "{{.MemUsage}}", postgres,
        ),
    }


def verify_process_crash(postgres, base_urls, token, process):
    title = f"Crash Test {uuid.uuid4()}"
    key = str(uuid.uuid4())
    payload = json.dumps({
        "title": title,
        "statement": "Crash test statement",
        "scope": "Crash test scope",
        "boundaries": "Crash test boundaries",
        "evidenceExpectations": "Crash test evidence",
    }).encode()
    headers = {
        "Authorization": f"Bearer {token}",
        "Content-Type": "application/json",
        "Idempotency-Key": key,
    }

    psql(postgres, f"""
        CREATE FUNCTION operations.benchmark_pause_crash_test() RETURNS trigger
        LANGUAGE plpgsql AS $$
        BEGIN
            IF NEW.title = '{title}' THEN
                PERFORM pg_sleep(8);
            END IF;
            RETURN NEW;
        END;
        $$;
        CREATE TRIGGER benchmark_pause_crash_test
        AFTER INSERT ON operations.missions FOR EACH ROW
        EXECUTE FUNCTION operations.benchmark_pause_crash_test();
    """)

    with concurrent.futures.ThreadPoolExecutor(max_workers=1) as executor:
        pending = executor.submit(request, f"{base_urls[0]}/api/v1/missions", "POST", payload, headers)
        deadline = time.monotonic() + 15
        while True:
            if pending.done():
                raise RuntimeError(f"Mutation completed before the crash: {pending.result()}")
            active = psql(postgres, """
                SELECT count(*) FROM pg_stat_activity
                WHERE wait_event = 'PgSleep' AND query LIKE '%INSERT INTO operations.missions%';
            """)
            if active == "1":
                break
            if time.monotonic() >= deadline:
                raise TimeoutError("The mutation did not reach the crash barrier.")
            time.sleep(0.1)
        command("powershell", "-NoProfile", "-Command", f"Stop-Process -Id {process.pid} -Force")
        process.wait(timeout=15)
        try:
            response = pending.result(timeout=15)
        except OSError:
            pass
        else:
            raise RuntimeError(f"The terminated API unexpectedly returned a response: {response}")

    psql(postgres, """
        SET statement_timeout = '15s';
        DROP TRIGGER benchmark_pause_crash_test ON operations.missions;
        DROP FUNCTION operations.benchmark_pause_crash_test();
    """)
    counts = psql(postgres, f"""
        SELECT (SELECT count(*) FROM operations.missions WHERE title = '{title}') || ',' ||
               (SELECT count(*) FROM operations.mutation_idempotency WHERE idempotency_key = '{key}');
    """)
    if counts != "0,0":
        raise RuntimeError(f"The aborted mutation was not rolled back: {counts}")

    def create_on_survivor():
        req = urllib.request.Request(
            f"{base_urls[1]}/api/v1/missions", data=payload, method="POST", headers=headers,
        )
        with urllib.request.urlopen(req, timeout=30) as response:
            if response.status != 201:
                raise RuntimeError(f"Unexpected retry status: {response.status}")
            return json.load(response)

    first = create_on_survivor()
    replay = create_on_survivor()
    counts = psql(postgres, f"""
        SELECT (SELECT count(*) FROM operations.missions WHERE title = '{title}') || ',' ||
               (SELECT count(*) FROM operations.mutation_idempotency WHERE idempotency_key = '{key}');
    """)
    if first != replay or counts != "1,1":
        raise RuntimeError(f"The surviving replica did not replay exactly one committed mutation: {counts}")
    return {"rollback_after_crash": True, "retry_and_replay": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--requests", type=int, default=2000)
    parser.add_argument("--concurrency", type=int, nargs="+", default=[16, 32])
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--label", required=True)
    parser.add_argument("--uncached", action="store_true", help="Disable mission output caching for baseline comparison.")
    parser.add_argument("--api-executable", type=Path, help="Use a published native API executable instead of the Release DLL.")
    parser.add_argument("--verify-process-crash", action="store_true", help="Verify rollback and retry after terminating one API replica.")
    args = parser.parse_args()
    if min(args.requests, *args.concurrency, args.runs) < 1:
        parser.error("requests, concurrency and runs must be positive")
    if args.api_executable and not args.api_executable.is_file():
        parser.error("--api-executable must name an existing file")

    containers = []
    processes = []
    with tempfile.TemporaryDirectory(prefix="ewewatch-benchmark-") as temp_dir:
        logs = []
        try:
            configured_host = os.environ.get("DOCKER_HOST")
            if configured_host and not configured_host.lower().startswith("npipe:////./pipe/"):
                raise RuntimeError(f"Refusing to benchmark against a non-local DOCKER_HOST: {configured_host}")
            docker_host = command("docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}")
            if not docker_host.lower().startswith("npipe:////./pipe/"):
                raise RuntimeError(f"Refusing to benchmark against a non-local Docker endpoint: {docker_host}")
            command("dotnet", "build", str(ROOT / "src" / "Platform.Api" / "Platform.Api.csproj"), "-c", "Release", "--no-restore")
            command("dotnet", "build", str(ROOT / "src" / "Platform.Migrations" / "Platform.Migrations.csproj"), "-c", "Release", "--no-restore")
            postgres = command(
                "docker", "run", "--detach", "--rm", "--pull=never", "-p", "127.0.0.1::5432",
                "-e", "POSTGRES_DB=ewewatch", "-e", "POSTGRES_USER=postgres",
                "-e", "POSTGRES_PASSWORD=benchmark-only", "postgres:18-alpine",
            )
            containers.append(postgres)
            keycloak = command(
                "docker", "run", "--detach", "--rm", "--pull=never", "-p", "127.0.0.1::8080",
                "-e", "KC_BOOTSTRAP_ADMIN_USERNAME=admin",
                "-e", "KC_BOOTSTRAP_ADMIN_PASSWORD=benchmark-only",
                "-e", "KC_HTTP_RELATIVE_PATH=/auth",
                "--mount", f"type=bind,source={REALM},target=/opt/keycloak/data/import/realm.json,readonly",
                "quay.io/keycloak/keycloak:26.5.0", "start-dev", "--import-realm",
            )
            containers.append(keycloak)
            pg_port = docker_port(postgres, 5432)
            kc_port = docker_port(keycloak, 8080)
            keycloak_url = f"http://127.0.0.1:{kc_port}/auth"
            issuer = f"{keycloak_url}/realms/ewe-watch"
            wait_until_ready(f"{issuer}/.well-known/openid-configuration")
            connection = f"Host=127.0.0.1;Port={pg_port};Database=ewewatch;Username=postgres;Password=benchmark-only"
            env_names = (
                "PATH", "SystemRoot", "WINDIR", "USERPROFILE", "APPDATA",
                "LOCALAPPDATA", "PROGRAMDATA", "TEMP", "TMP", "DOTNET_ROOT",
                "DOTNET_CLI_HOME", "DOTNET_MULTILEVEL_LOOKUP",
            )
            env = {key: os.environ[key] for key in env_names if key in os.environ}
            env.update({
                "ConnectionStrings__ewewatch": connection,
                "EWEWATCH_DB_PASSWORD_FILE": str(Path(temp_dir) / "no-database-password-file"),
                "EWEWATCH_DEV_BOOTSTRAP_OPERATOR": "false",
                "ASPNETCORE_ENVIRONMENT": "Production",
                "DOTNET_ENVIRONMENT": "Production",
                "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                "OTEL_SDK_DISABLED": "true",
                "DataProtection__KeysPath": str(Path(temp_dir) / "keys"),
                "Auth__Issuer": issuer,
                "Auth__PublicBaseUrl": "http://localhost",
                "Auth__KeycloakInternalBaseUrl": keycloak_url,
                "Auth__RequireHttpsMetadata": "false",
                "Auth__OperatorClientSecretFile": str(Path(temp_dir) / "no-operator-secret-file"),
                "Quotas__AgentMissionCreatesPerWindow": "10000000",
                "OutputCache__MissionEnabled": str(not args.uncached).lower(),
                "OutputCache__BenchmarkCacheHeader": "true",
                "Quotas__AgentWritesPerWindow": "10000000",
                "Quotas__GlobalRequestsPerWindow": "10000000",
            })
            command("dotnet", str(MIGRATIONS_DLL), env=env)
            psql(postgres, """
                INSERT INTO operations.missions
                    (id, title, statement, scope, boundaries, evidence_expectations, tags,
                     status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at)
                SELECT ('00000000-0000-7000-8000-' || lpad(to_hex(n), 12, '0'))::uuid,
                    'Benchmark Seed ' || n, 'Statement', 'Scope', 'Boundaries', 'Evidence',
                    '{}', 'active', false, false, true, 1, now(), now()
                FROM generate_series(1, 1000) n;
            """)
            base_urls = [f"http://127.0.0.1:{free_port()}" for _ in range(2)]
            for index, base_url in enumerate(base_urls):
                log = open(Path(temp_dir) / f"api-{index}.log", "w", encoding="utf-8")
                logs.append(log)
                process_env = env | {"ASPNETCORE_URLS": base_url}
                api_command = [str(args.api_executable.resolve())] if args.api_executable else ["dotnet", str(API_DLL)]
                process = subprocess.Popen(
                    api_command, cwd=ROOT, env=process_env, stdout=log,
                    stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NEW_PROCESS_GROUP,
                )
                processes.append(process)
                wait_until_ready(f"{base_url}/health/ready", process)
            registration = request_json(
                f"{base_urls[0]}/api/v1/auth/register",
                {"client_name": "benchmark-agent", "token_endpoint_auth_method": "client_secret_post",
                 "scope": "agent:read agent:write"},
                {"Idempotency-Key": str(uuid.uuid4())},
            )
            token_request = urllib.request.Request(
                f"{issuer}/protocol/openid-connect/token",
                data=urllib.parse.urlencode({
                    "grant_type": "client_credentials", "client_id": registration["client_id"],
                    "client_secret": registration["client_secret"],
                    "scope": "agent:read agent:write",
                }).encode(),
                method="POST",
            )
            with urllib.request.urlopen(token_request, timeout=30) as response:
                token = json.load(response)["access_token"]
            if args.verify_process_crash:
                print(json.dumps(verify_process_crash(postgres, base_urls, token, processes[0]), indent=2))
                return
            warmup = workload(base_urls, token, min(args.requests, 200), args.concurrency[0], "hot")
            if warmup["errors"]:
                raise RuntimeError(f"Benchmark warmup returned unexpected statuses: {warmup['unexpected_statuses']}")
            if not args.uncached and warmup["cache_hits"] == 0:
                raise RuntimeError("The mission output cache did not serve any hits during warmup.")
            if args.uncached and warmup["cache_hits"] != 0:
                raise RuntimeError("The uncached baseline unexpectedly served cached mission output.")
            measurements = []
            for concurrency in args.concurrency:
                for _ in range(args.runs):
                    for scenario in ("hot", "cold", "mixed"):
                        if scenario == "cold":
                            psql(postgres, """
                                UPDATE operations.missions SET updated_at = clock_timestamp()
                                WHERE id = '00000000-0000-7000-8000-000000000001';
                            """)
                        count = min(args.requests, 1000) if scenario == "cold" else args.requests
                        measurement = workload(base_urls, token, count, concurrency, scenario)
                        measurement["resources"] = resource_usage(processes, postgres)
                        measurements.append(measurement)
                        if scenario == "mixed":
                            psql(postgres, "DELETE FROM operations.missions WHERE title LIKE 'Benchmark Run %';")
            print(json.dumps({"label": args.label, "warmup": warmup, "measurements": measurements}, indent=2))
            if any(measurement["errors"] for measurement in measurements):
                raise RuntimeError("Benchmark returned unexpected HTTP statuses; see measurements above.")
        finally:
            cleanup_errors = []
            for process in processes:
                if process.poll() is None:
                    result = subprocess.run(
                        ["powershell", "-NoProfile", "-Command", f"Stop-Process -Id {process.pid}"],
                        capture_output=True, text=True,
                    )
                    if result.returncode and process.poll() is None:
                        cleanup_errors.append(f"Could not stop API process {process.pid}: {result.stderr.strip()}")
                try:
                    process.wait(timeout=30)
                except subprocess.TimeoutExpired:
                    cleanup_errors.append(f"API process {process.pid} did not exit")
            for log in logs:
                log.close()
            for container in reversed(containers):
                result = subprocess.run(["docker", "rm", "-f", container], capture_output=True, text=True)
                if result.returncode and "No such container" not in result.stderr:
                    cleanup_errors.append(f"Could not remove container {container}: {result.stderr.strip()}")
            if cleanup_errors:
                print("\n".join(cleanup_errors), file=sys.stderr)
                raise RuntimeError("Benchmark cleanup failed; see errors above.")


if __name__ == "__main__":
    main()
