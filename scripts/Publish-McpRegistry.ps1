#Requires -Version 7.0
[CmdletBinding()]
param(
    [switch] $Publish,
    [string] $PublisherPath = 'mcp-publisher'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$manifestPath = Join-Path $root 'server.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json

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

if (!$Publish) {
    Write-Output "Validated $($manifest.name)@$($manifest.version), source versions, and deployed server card. Nothing published."
    return
}

& $PublisherPath publish $manifestPath
if ($LASTEXITCODE -ne 0) { throw 'Registry publication failed. Check registry state before retrying.' }
$name = [uri]::EscapeDataString($manifest.name)
$version = [uri]::EscapeDataString($manifest.version)
$entry = Invoke-RestMethod "https://registry.modelcontextprotocol.io/v0.1/servers/$name/versions/$version" -TimeoutSec 30
if ($entry.server.name -cne $manifest.name -or $entry.server.version -cne $manifest.version -or
    $entry._meta.'io.modelcontextprotocol.registry/official'.status -ne 'active') {
    throw 'Publication returned success, but active registry entry could not be verified.'
}
Write-Output "Verified active registry entry: $($manifest.name)@$($manifest.version)"
