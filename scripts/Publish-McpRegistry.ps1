#Requires -Version 7.4
[CmdletBinding()]
param(
    [switch] $Publish,
    [string] $PublisherPath = 'mcp-publisher',
    [string] $ReleaseDirectory = (Split-Path $PSScriptRoot -Parent),
    [string] $ReleaseTag,
    [switch] $GitHubOidc
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($ReleaseDirectory)
$manifestPath = Join-Path $root 'server.json'
$manifestJson = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8
$manifest = $manifestJson | ConvertFrom-Json
if ($ReleaseTag -and ($ReleaseTag -notmatch '\Av[0-9]+\.[0-9]+\.[0-9]+(?:-[a-zA-Z0-9.-]+)?\z' -or
    $ReleaseTag.Substring(1) -cne $manifest.version)) {
    throw "Release tag '$ReleaseTag' does not match manifest version '$($manifest.version)'."
}
if ($manifest.name -cne 'io.github.SheepReaper/ewe-watch') { throw 'Unexpected registry namespace or server name.' }

function Test-MetadataMatch($Server) {
    # Ignore object-key ordering, but preserve every field, value and array order.
    return [System.Text.Json.Nodes.JsonNode]::DeepEquals(
        [System.Text.Json.Nodes.JsonNode]::Parse($manifestJson),
        [System.Text.Json.Nodes.JsonNode]::Parse(($Server | ConvertTo-Json -Depth 100 -Compress)))
}

# Guard both advertised versions without changing the application's release mechanism.
$program = Get-Content (Join-Path $root 'src/Platform.Api/Program.cs') -Raw -Encoding utf8
$discovery = Get-Content (Join-Path $root 'src/Platform.Api/Endpoints/DiscoveryEndpoints.cs') -Raw -Encoding utf8
$handshake = [regex]::Match($program, 'ServerInfo\s*=\s*new\(\)\s*\{\s*Name\s*=\s*"ewe-watch",\s*Version\s*=\s*"([^"]+)"')
$card = [regex]::Match($discovery, 'new McpServerCardInfo\("ewe-watch",\s*"([^"]+)"[^\r\n]+\r?\n\s*"ewe-watch",\s*\r?\n\s*"([^"]+)"')
if (!$handshake.Success -or !$card.Success) {
    throw 'Cannot locate MCP versions in source. Update this release check if their declarations changed.'
}
foreach ($version in @($handshake.Groups[1].Value, $card.Groups[1].Value, $card.Groups[2].Value)) {
    if ($version -cne $manifest.version) { throw "Source version '$version' differs from manifest '$($manifest.version)'." }
}

& $PublisherPath validate $manifestPath
if ($LASTEXITCODE -ne 0) { throw 'Registry manifest validation failed.' }

$serverCard = Invoke-RestMethod "$($manifest.websiteUrl.TrimEnd('/'))/.well-known/mcp/server-card.json" -TimeoutSec 30
if ($serverCard.version -cne $manifest.version -or $serverCard.serverInfo.version -cne $manifest.version) {
    throw 'Deploy the matching MCP version before publishing its registry listing.'
}
if ($serverCard.transport.endpoint -cne $manifest.remotes[0].url -or $serverCard.transport.type -cne $manifest.remotes[0].type) {
    throw 'Deployed transport differs from the registry manifest.'
}
if ($serverCard.name -cne 'ewe-watch' -or $serverCard.serverInfo.name -cne 'ewe-watch') {
    throw 'Deployed MCP server identity differs from EweWatch.'
}

$name = [uri]::EscapeDataString($manifest.name)
$version = [uri]::EscapeDataString($manifest.version)
$entryUrl = "https://registry.modelcontextprotocol.io/v0.1/servers/$name/versions/$version"
$entry = $null
$versionMissing = $false
try { $entry = Invoke-RestMethod $entryUrl -TimeoutSec 30 }
catch {
    # Only an explicit 404 permits publication; outages/auth errors must fail closed.
    if ([int]$_.Exception.Response.StatusCode -ne 404) { throw }
    $versionMissing = $true
}
if (!$versionMissing) {
    if ($null -eq $entry) { throw 'Received an empty registry response without a 404. Publication refused.' }
    if (!(Test-MetadataMatch $entry.server)) { throw 'This registry version already exists with different metadata. Choose a new version.' }
    if ($entry._meta.'io.modelcontextprotocol.registry/official'.status -ne 'active') {
        throw 'This registry version exists but is not active. Review its lifecycle status manually.'
    }
    Write-Output "Already published with identical metadata: $($manifest.name)@$($manifest.version). Nothing changed."
    return
}

if (!$Publish) {
    Write-Output "Validated $($manifest.name)@$($manifest.version), source versions, and deployed server card. Nothing published."
    return
}

if ($GitHubOidc) {
    & $PublisherPath login github-oidc --registry https://registry.modelcontextprotocol.io
    if ($LASTEXITCODE -ne 0) { throw 'Registry OIDC authentication failed.' }
}
& $PublisherPath publish $manifestPath
if ($LASTEXITCODE -ne 0) { throw 'Registry publication failed. Check registry state before retrying.' }
$entry = Invoke-RestMethod $entryUrl -TimeoutSec 30
if (!(Test-MetadataMatch $entry.server) -or
    $entry._meta.'io.modelcontextprotocol.registry/official'.status -ne 'active') {
    throw 'Registry publication verification failed: metadata or active status does not match.'
}
Write-Output "Verified active registry entry: $($manifest.name)@$($manifest.version)"
