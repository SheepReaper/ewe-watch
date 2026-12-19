#Requires -Version 7.4
<#
.SYNOPSIS
Rehearsable Keycloak scope migration. Dry-run by default; never rotates agent credentials.
.DESCRIPTION
Set KEYCLOAK_ADMIN_TOKEN in this process from an operator-managed short-lived admin
token. No token is written to the journal. Stop concurrent registration/configuration
changes while applying. Existing access tokens keep their scopes until expiry.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][uri]$KeycloakBaseUrl,
    [string]$Realm = 'ewe-watch',
    [string[]]$ClientId = @(),
    [switch]$AllAgentClients,
    [switch]$RealmOnly,
    [Parameter(Mandatory)][string]$JournalPath,
    [switch]$Apply,
    [switch]$Rollback
)
$ErrorActionPreference = 'Stop'
if ($RealmOnly -and ($AllAgentClients -or $ClientId.Count)) { throw 'Select realm-only or existing clients, not both.' }
if ($Apply -and -not $Rollback -and -not $RealmOnly -and -not $AllAgentClients -and -not $ClientId.Count) {
    throw 'Select -RealmOnly, -ClientId, or explicitly acknowledge -AllAgentClients. Migrated clients must send an explicit token scope.'
}
if ($KeycloakBaseUrl.Scheme -ne 'https' -and -not ($KeycloakBaseUrl.Scheme -eq 'http' -and $KeycloakBaseUrl.IsLoopback)) {
    throw 'Use HTTPS, or loopback HTTP for an isolated rehearsal.'
}
if ($KeycloakBaseUrl.UserInfo -or $KeycloakBaseUrl.Query -or $KeycloakBaseUrl.Fragment) { throw 'Use a base URL without userinfo, query or fragment.' }
if (-not $env:KEYCLOAK_ADMIN_TOKEN) { throw 'Provide a short-lived KEYCLOAK_ADMIN_TOKEN through the process environment.' }
$base = $KeycloakBaseUrl.AbsoluteUri.TrimEnd('/')
$admin = "$base/admin/realms/$([uri]::EscapeDataString($Realm))"
$headers = @{ Authorization = "Bearer $env:KEYCLOAK_ADMIN_TOKEN" }
function Request([string]$Path, [string]$Method = 'Get', $Body = $null) {
    $requestParameters = @{ Uri="$admin$Path"; Headers=$headers; Method=$Method; MaximumRedirection=0; TimeoutSec=30 }
    if ($null -ne $Body) { $requestParameters.ContentType='application/json'; $requestParameters.Body=[Text.Encoding]::UTF8.GetBytes(($Body|ConvertTo-Json -Depth 30)) }
    # Do not print exception details containing request headers or authority payloads.
    try { $response=Invoke-RestMethod @requestParameters; return $response } catch { throw "Keycloak $Method $Path failed; inspect state and the migration journal before retrying." }
}
function Save-Journal {
    $temporary=$JournalPath+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    $journal|ConvertTo-Json -Depth 30|Set-Content -LiteralPath $temporary -Encoding utf8
    [IO.File]::Move($temporary,[IO.Path]::GetFullPath($JournalPath),$true)
}
function Names($Scopes) { @($Scopes | ForEach-Object { $_.name } | Sort-Object -Unique -CaseSensitive) }
function Same($A, $B) { -not (Compare-Object @($A|Sort-Object -CaseSensitive) @($B|Sort-Object -CaseSensitive) -CaseSensitive) }
function Set-Assignments($Client, [string]$Kind, $Names) {
    $current=@(Request "/clients/$($Client.id)/$Kind-client-scopes")
    foreach ($name in $Names) {
        if ($name -cnotin @($current.name)) {
            if (-not $scopeIds.ContainsKey($name)) { throw "Unknown scope: $name" }
            $null=Request "/clients/$($Client.id)/$Kind-client-scopes/$($scopeIds[$name])" 'Put'
        }
    }
    foreach ($scope in $current) {
        if ($scope.name -cnotin $Names) { $null=Request "/clients/$($Client.id)/$Kind-client-scopes/$($scope.id)" 'Delete' }
    }
}
function Set-RealmDefaults($Names) {
    $current=@(Request '/default-default-client-scopes')
    foreach ($name in $Names) {
        if ($name -cnotin @($current.name)) { $null=Request "/default-default-client-scopes/$($scopeIds[$name])" 'Put' }
    }
    foreach ($scope in $current) {
        if ($scope.name -cnotin $Names) { $null=Request "/default-default-client-scopes/$($scope.id)" 'Delete' }
    }
}
$realmDefaults=Names @(Request '/default-default-client-scopes')
$scopeIds=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($s in @(Request '/client-scopes')) { $scopeIds[$s.name]=$s.id }
if ($Rollback) {
    $journal=Get-Content -LiteralPath $JournalPath -Raw -Encoding utf8|ConvertFrom-Json -AsHashtable
    if ($journal.schema -ne 1 -or $journal.baseUrl -cne $base -or $journal.realm -cne $Realm) { throw 'Journal target/schema mismatch.' }
    if ($journal.status -cnotin @('planned','creating-basic','applying','complete')) { throw 'This journal is terminal or incompatible; it cannot be rolled back again.' }
    if (-not $Apply) { @{dryRun=$true;rollback=$true;clients=@($journal.clients).Count}|ConvertTo-Json; return }
    # Restore only scope assignments and realm defaults, never secrets/subjects/roles.
    foreach ($client in $journal.clients) {
        $actual=Request "/clients/$($client.id)"
        if ($actual.clientId -cne $client.clientId) { throw 'Client identity changed; stop rollback.' }
        Set-Assignments $client 'optional' $client.optional
        Set-Assignments $client 'default' $client.defaults
        Set-Assignments $client 'optional' $client.optional
        if (-not (Same (Names @(Request "/clients/$($client.id)/default-client-scopes")) $client.defaults) -or
            -not (Same (Names @(Request "/clients/$($client.id)/optional-client-scopes")) $client.optional)) { throw 'Rollback read-back failed.' }
    }
    Set-RealmDefaults $journal.realmDefaults
    if (-not (Same (Names @(Request '/default-default-client-scopes')) $journal.realmDefaults)) { throw 'Realm rollback read-back failed.' }
    # Retain additive identity/audience mappers: clients registered since apply may
    # depend on them. They grant no additional agent permissions. Never delete a
    # shared mapper by name during rollback of selected client assignments.
    $journal.status='rolled-back'; Save-Journal
    @{rolledBack=$true;clients=@($journal.clients).Count}|ConvertTo-Json; return
}
if (Test-Path -LiteralPath $JournalPath) { throw 'Journal already exists; reconcile or roll it back rather than overwriting evidence.' }
$clients=[Collections.Generic.List[object]]::new()
$matchedClients=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
for ($first=0; -not $RealmOnly; $first+=100) {
    $page=@(Request "/clients?first=$first&max=100")
    foreach ($client in $page) {
        if ($client.protocol -ne 'openid-connect' -or -not $client.serviceAccountsEnabled -or $client.standardFlowEnabled -or $client.implicitFlowEnabled -or $client.directAccessGrantsEnabled -or $client.publicClient) { continue }
        if ($ClientId.Count -and $client.clientId -cnotin $ClientId) { continue }
        $null=$matchedClients.Add($client.clientId)
        $defaults=Names @(Request "/clients/$($client.id)/default-client-scopes")
        $agents=@($defaults | Where-Object { $_ -cin @('agent:read','agent:write') })
        if (-not $agents.Count) { continue }
        $optional=Names @(Request "/clients/$($client.id)/optional-client-scopes")
        $clients.Add(@{id=$client.id;clientId=$client.clientId;defaults=@($defaults);optional=@($optional);
            desiredDefaults=@(@($defaults|Where-Object {$_ -cnotin @('agent:read','agent:write')})+'basic'|Sort-Object -Unique -CaseSensitive);
            desiredOptional=@(@(@($optional)+$agents)|Where-Object {$_ -cne 'basic'}|Sort-Object -Unique -CaseSensitive)})
    }
    if ($page.Count -lt 100) { break }
}
foreach ($requestedClient in $ClientId) {
    if (-not $matchedClients.Contains($requestedClient)) { throw 'A selected client was not found or is not an eligible confidential machine client; no migration was applied.' }
}
$desiredRealmDefaults=@(@($realmDefaults|Where-Object {$_ -cnotin @('agent:read','agent:write')})+'basic'|Sort-Object -Unique -CaseSensitive)
$journal=@{schema=1;baseUrl=$base;realm=$Realm;status='planned';realmDefaults=@($realmDefaults);clients=@($clients.ToArray());basicCreated=$false;mapperAdditions=@()}
if (-not $Apply) { @{dryRun=$true;clients=$clients.Count;realmDefaultsBefore=$journal.realmDefaults;realmDefaultsAfter=$desiredRealmDefaults;basicScopePresent=$scopeIds.ContainsKey('basic')}|ConvertTo-Json -Depth 5; return }
Save-Journal
$template=Get-Content (Join-Path $PSScriptRoot '../deploy/keycloak/ewe-watch-realm.json') -Raw -Encoding utf8|ConvertFrom-Json
if (-not $scopeIds.ContainsKey('basic')) {
    # Use the same standard Keycloak identity mappers as the checked-in realm.
    $basic=$template.clientScopes|Where-Object name -ceq 'basic'
    if (-not $basic) { throw 'Standard basic scope template missing.' }
    $journal.status='creating-basic'; Save-Journal
    $null=Request '/client-scopes' 'Post' $basic
    foreach ($s in @(Request '/client-scopes')) { $scopeIds[$s.name]=$s.id }
    if (-not $scopeIds.ContainsKey('basic')) { throw 'Basic scope creation not confirmed.' }
    $journal.basicCreated=$true; Save-Journal
}
# Explicit RFC 7591 scopes can replace automatic realm defaults during creation.
# Put the API audience on each permission scope as well as retaining legacy defaults.
foreach ($name in @('basic','agent:read','agent:write')) {
    if (-not $scopeIds.ContainsKey($name)) { throw "Required scope missing: $name" }
    $expectedScope=$template.clientScopes|Where-Object name -ceq $name
    foreach ($expected in @($expectedScope.protocolMappers)) {
        $models=@(Request "/client-scopes/$($scopeIds[$name])/protocol-mappers/models")
        $matches=@($models|Where-Object name -ceq $expected.name)
        if ($matches.Count -gt 1) { throw 'Ambiguous mapper name; stop migration.' }
        if ($matches.Count -eq 1) {
            if ($matches[0].protocolMapper -cne $expected.protocolMapper) { throw 'Existing mapper has unexpected behavior.' }
            foreach ($property in $expected.config.PSObject.Properties) {
                if ($matches[0].config.($property.Name) -cne $property.Value) { throw 'Existing mapper configuration differs; inspect before migrating.' }
            }
        } else {
            $addition=@{scope=$name;name=$expected.name;id=$null}
            $journal.mapperAdditions+=$addition; Save-Journal
            $null=Request "/client-scopes/$($scopeIds[$name])/protocol-mappers/models" 'Post' $expected
            $confirmed=@(Request "/client-scopes/$($scopeIds[$name])/protocol-mappers/models"|Where-Object name -ceq $expected.name)
            if ($confirmed.Count -ne 1) { throw 'Mapper creation not confirmed.' }
            $addition.id=$confirmed[0].id; Save-Journal
        }
    }
}
$journal.status='applying'; Save-Journal
Set-RealmDefaults $desiredRealmDefaults
foreach ($client in $clients) {
    # Keycloak keeps one assignment kind per scope. Adding an optional assignment
    # while it is still default is ignored, so remove the defaults first. Existing
    # access tokens are unaffected; keep registration/token provisioning paused.
    Set-Assignments $client 'optional' @($client.optional|Where-Object {$_ -cne 'basic'})
    Set-Assignments $client 'default' $client.desiredDefaults
    Set-Assignments $client 'optional' $client.desiredOptional
    if (-not (Same (Names @(Request "/clients/$($client.id)/default-client-scopes")) $client.desiredDefaults) -or
        -not (Same (Names @(Request "/clients/$($client.id)/optional-client-scopes")) $client.desiredOptional)) { throw 'Client migration read-back failed.' }
}
if (-not (Same (Names @(Request '/default-default-client-scopes')) $desiredRealmDefaults)) { throw 'Realm migration read-back failed.' }
$journal.status='complete'; Save-Journal
@{applied=$true;clients=$clients.Count;existingTokens='Unchanged until expiration; renew to test reduced scopes.'}|ConvertTo-Json
