#Requires -Version 7.4
# Self-contained command-boundary tests; never contact the registry or authenticate.
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$fixture = [IO.Directory]::CreateTempSubdirectory('ewewatch-mcp-tests-').FullName
$global:McpRegistryTestState = @{ Failures = 0 }

function Invoke-RestMethod {
    param([string] $Uri, [int] $TimeoutSec)
    if ($Uri.EndsWith('/server-card.json')) {
        return @{
            name = 'ewe-watch'; version = $global:McpRegistryTestState.DeployedVersion
            revision = $global:McpRegistryTestState.DeployedRevision
            serverInfo = @{ name = 'ewe-watch'; version = $global:McpRegistryTestState.DeployedVersion }
            transport = @{ type = 'streamable-http'; endpoint = $global:McpRegistryTestState.Manifest.remotes[0].url }
        }
    }
    if ($global:McpRegistryTestState.RegistryStatus -ne 200 -and !$global:McpRegistryTestState.Published) {
        $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$global:McpRegistryTestState.RegistryStatus)
        throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Registry response', $response)
    }
    if ($global:McpRegistryTestState.NullLookup) { return $null }
    $server = $global:McpRegistryTestState.Manifest | ConvertTo-Json -Depth 20 | ConvertFrom-Json
    if ($global:McpRegistryTestState.Conflict -or ($global:McpRegistryTestState.Published -and $global:McpRegistryTestState.BadVerification)) { $server.description = 'Conflicting metadata' }
    $reordered = [ordered]@{}
    foreach ($property in ($server.PSObject.Properties | Sort-Object Name -Descending)) { $reordered[$property.Name] = $property.Value }
    return @{ server = $reordered; _meta = @{ 'io.modelcontextprotocol.registry/official' = @{ status = $global:McpRegistryTestState.Lifecycle } } }
}

function Test-Publisher {
    $global:McpRegistryTestState.Calls.Add(($args -join ' '))
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'validate' -and $global:McpRegistryTestState.BadValidation) { $global:LASTEXITCODE = 1 }
    if ($args[0] -eq 'login' -and $global:McpRegistryTestState.BadLogin) { $global:LASTEXITCODE = 1 }
    if ($args[0] -eq 'publish') {
        if ($global:McpRegistryTestState.BadPublish) { $global:LASTEXITCODE = 1 }
        else { $global:McpRegistryTestState.Published = $true }
    }
}

function Test-Case {
    param([string] $Name, [scriptblock] $Arrange, [string] $ExpectedError, [bool] $Publish = $true)
    $global:McpRegistryTestState.Calls = [Collections.Generic.List[string]]::new()
    $global:McpRegistryTestState.Manifest = Get-Content (Join-Path $root 'server.template.json') -Raw | ConvertFrom-Json
    $global:McpRegistryTestState.Manifest | Add-Member version '1.2.3'
    $global:McpRegistryTestState.Manifest | Add-Member '$schema' 'https://static.modelcontextprotocol.io/schemas/2025-12-11/server.schema.json'
    $global:McpRegistryTestState.DeployedVersion = $global:McpRegistryTestState.Manifest.version
    $global:McpRegistryTestState.DeployedRevision = 'a' * 40
    $global:McpRegistryTestState.RegistryStatus = 200
    $global:McpRegistryTestState.NullLookup = $false
    $global:McpRegistryTestState.Lifecycle = 'active'
    $global:McpRegistryTestState.Conflict = $global:McpRegistryTestState.BadVerification = $global:McpRegistryTestState.BadValidation = $global:McpRegistryTestState.BadPublish = $global:McpRegistryTestState.BadLogin = $global:McpRegistryTestState.Published = $false
    $global:McpRegistryTestState.Tag = "v$($global:McpRegistryTestState.Manifest.version)"
    $global:McpRegistryTestState.ExpectedCommands = @('validate')
    $global:McpRegistryTestState.Manifest | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $fixture 'server.json') -Encoding utf8
    @{ version = $global:McpRegistryTestState.Manifest.version; revision = $global:McpRegistryTestState.DeployedRevision } |
        ConvertTo-Json | Set-Content (Join-Path $fixture 'build-identity.json') -Encoding utf8
    & $Arrange
    $failure = $null
    try {
        & (Join-Path $root 'scripts/Publish-McpRegistry.ps1') -ReleaseDirectory $fixture -ReleaseTag $global:McpRegistryTestState.Tag `
            -ExpectedRevision ('a' * 40) -PublisherPath Test-Publisher -Publish:$Publish -GitHubOidc | Out-Null
    }
    catch { $failure = $_.Exception.Message }
    $commands = @($global:McpRegistryTestState.Calls | ForEach-Object { ($_ -split ' ')[0] })
    if (($ExpectedError -and $failure -notlike "*$ExpectedError*") -or (!$ExpectedError -and $failure) -or
        (($commands -join ',') -ne ($global:McpRegistryTestState.ExpectedCommands -join ','))) {
        Write-Host "FAIL $Name; error='$failure'; commands='$($commands -join ',')'"
        $global:McpRegistryTestState.Failures++
    }
    else { Write-Host "PASS $Name" }
}

try {
    Test-Case 'Identical active entry skips authentication and publish' {}
    Test-Case 'Metadata conflict fails before authentication' { $global:McpRegistryTestState.Conflict = $true } 'different metadata'
    Test-Case 'Inactive entry is not silently reactivated' { $global:McpRegistryTestState.Lifecycle = 'deprecated' } 'not active'
    Test-Case 'Missing version authenticates, publishes once and verifies' {
        $global:McpRegistryTestState.RegistryStatus = 404; $global:McpRegistryTestState.ExpectedCommands = @('validate', 'login', 'publish')
    }
    Test-Case 'Dry run never authenticates or publishes' { $global:McpRegistryTestState.RegistryStatus = 404 } -Publish $false
    Test-Case 'Unavailable registry does not mean missing version' { $global:McpRegistryTestState.RegistryStatus = 503 } 'Registry response'
    Test-Case 'Successful null lookup cannot authenticate or publish' { $global:McpRegistryTestState.NullLookup = $true } 'empty registry response'
    Test-Case 'Undeployed version cannot publish' { $global:McpRegistryTestState.DeployedVersion = '0.0.0' } 'Deploy the matching'
    Test-Case 'Tag must match manifest' { $global:McpRegistryTestState.Tag = 'v999.0.0'; $global:McpRegistryTestState.ExpectedCommands = @() } 'does not match'
    Test-Case 'Build version must match manifest' {
        $p = Join-Path $fixture 'build-identity.json'
        $identity = Get-Content $p -Raw | ConvertFrom-Json
        $identity.version = '999.0.0'
        $identity | ConvertTo-Json | Set-Content $p -Encoding utf8
        $global:McpRegistryTestState.ExpectedCommands = @()
    } 'Build version'
    Test-Case 'Wrong deployed revision cannot publish' { $global:McpRegistryTestState.DeployedRevision = 'b' * 40 } 'revision'
    Test-Case 'Build revision must match selected release' {
        $p = Join-Path $fixture 'build-identity.json'
        $identity = Get-Content $p -Raw | ConvertFrom-Json
        $identity.revision = 'b' * 40
        $identity | ConvertTo-Json | Set-Content $p -Encoding utf8
        $global:McpRegistryTestState.ExpectedCommands = @()
    } 'Build revision'
    Test-Case 'Publisher validation failure stops before network calls' { $global:McpRegistryTestState.BadValidation = $true } 'validation failed'
    Test-Case 'Publish failure is not retried' {
        $global:McpRegistryTestState.RegistryStatus = 404; $global:McpRegistryTestState.BadPublish = $true; $global:McpRegistryTestState.ExpectedCommands = @('validate', 'login', 'publish')
    } 'publication failed'
    Test-Case 'OIDC authentication failure cannot publish' {
        $global:McpRegistryTestState.RegistryStatus = 404; $global:McpRegistryTestState.BadLogin = $true
        $global:McpRegistryTestState.ExpectedCommands = @('validate', 'login')
    } 'OIDC authentication failed'
    Test-Case 'Published metadata is verified in full' {
        $global:McpRegistryTestState.RegistryStatus = 404; $global:McpRegistryTestState.BadVerification = $true; $global:McpRegistryTestState.ExpectedCommands = @('validate', 'login', 'publish')
    } 'verification failed'
}
finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (![IO.Path]::GetFullPath($fixture).StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        !(Split-Path $fixture -Leaf).StartsWith('ewewatch-mcp-tests-')) { throw 'Unexpected fixture cleanup path' }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
$failures = $global:McpRegistryTestState.Failures
Remove-Variable -Name McpRegistryTestState -Scope Global
if ($failures) { throw "$failures MCP publication tests failed" }
