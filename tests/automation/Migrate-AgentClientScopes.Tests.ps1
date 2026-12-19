#Requires -Version 7.4
# Real Keycloak rehearsal. Uses only a disposable, loopback-bound container.
param([switch]$LegacyOptionalBasic)
$ErrorActionPreference='Stop'
$root=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$fixture=[IO.Directory]::CreateTempSubdirectory('ewewatch-scope-tests-').FullName
$name='ewewatch-scope-tests-'+[guid]::NewGuid().ToString('N').Substring(0,10)
$previousToken=$env:KEYCLOAK_ADMIN_TOKEN
$started=$false
function Assert($Condition, $Message) { if (-not $Condition) { throw $Message } }
function Claims($Token) {
    $value=$Token.Split('.')[1].Replace('-','+').Replace('_','/')
    $value=$value.PadRight([int]([Math]::Ceiling($value.Length/4)*4),'=')
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value))|ConvertFrom-Json
}
try {
    $realm=Get-Content "$root/deploy/keycloak/ewe-watch-realm.json" -Raw -Encoding utf8|ConvertFrom-Json
    # Reconstruct the old assignment behavior, not a second implementation of the migration.
    if(-not $LegacyOptionalBasic){$realm.clientScopes=@($realm.clientScopes|Where-Object name -ne 'basic')}
    foreach($scope in $realm.clientScopes|Where-Object name -in @('agent:read','agent:write')) { $scope.PSObject.Properties.Remove('protocolMappers') }
    $realm.defaultDefaultClientScopes=@('agent:read','agent:write','ewe-watch-api-audience')
    foreach($policy in $realm.components.'org.keycloak.services.clientregistration.policy.ClientRegistrationPolicy'|Where-Object providerId -eq 'allowed-client-templates') {
        $policy.config.'allowed-client-scopes'=@($policy.config.'allowed-client-scopes'|Where-Object {$_ -ne 'basic'})
    }
    $realm|ConvertTo-Json -Depth 50|Set-Content "$fixture/realm.json" -Encoding utf8
    $container=& docker run -d --name $name -p '127.0.0.1::8080' -e KC_BOOTSTRAP_ADMIN_USERNAME=admin -e KC_BOOTSTRAP_ADMIN_PASSWORD=scope-test-admin --mount "type=bind,source=$fixture/realm.json,target=/opt/keycloak/data/import/realm.json,readonly" quay.io/keycloak/keycloak:26.5.0 start-dev --import-realm
    Assert ($LASTEXITCODE -eq 0) 'Could not start isolated Keycloak.'
    $started=$true
    $binding=(& docker port $name 8080/tcp).Trim()
    $base="http://$binding"
    $deadline=[DateTime]::UtcNow.AddSeconds(100)
    do {
        try { $null=Invoke-RestMethod "$base/realms/ewe-watch/.well-known/openid-configuration" -TimeoutSec 2; break }
        catch { if([DateTime]::UtcNow -ge $deadline){throw 'Keycloak readiness timed out.'}; Start-Sleep -Milliseconds 500 }
    } while($true)
    $adminToken=Invoke-RestMethod "$base/realms/master/protocol/openid-connect/token" -Method Post -Body @{grant_type='password';client_id='admin-cli';username='admin';password='scope-test-admin'}
    $env:KEYCLOAK_ADMIN_TOKEN=$adminToken.access_token
    $headers=@{Authorization="Bearer $($adminToken.access_token)"}
    $admin="$base/admin/realms/ewe-watch"
    $legacy=@{clientId='legacy-agent';protocol='openid-connect';enabled=$true;serviceAccountsEnabled=$true;standardFlowEnabled=$false;implicitFlowEnabled=$false;directAccessGrantsEnabled=$false;publicClient=$false;fullScopeAllowed=$false;defaultClientScopes=@('agent:read','agent:write','ewe-watch-api-audience');optionalClientScopes=@()}
    if($LegacyOptionalBasic){$legacy.optionalClientScopes=@('basic')}
    $null=Invoke-RestMethod "$admin/clients" -Headers $headers -Method Post -ContentType application/json -Body ($legacy|ConvertTo-Json)
    $client=(Invoke-RestMethod "$admin/clients?clientId=legacy-agent" -Headers $headers)[0]
    $secret=(Invoke-RestMethod "$admin/clients/$($client.id)/client-secret" -Headers $headers).value
    $tokenUrl="$base/realms/ewe-watch/protocol/openid-connect/token"
    function Token($Scope, $Id='legacy-agent', $Secret=$secret) {
        $body=@{grant_type='client_credentials';client_id=$Id;client_secret=$Secret}
        if ($null -ne $Scope) { $body.scope=$Scope }
        Invoke-RestMethod $tokenUrl -Method Post -Body $body
    }
    $before=Token 'agent:read'
    Assert ('agent:write' -in $before.scope.Split(' ')) 'Fixture did not reproduce the original downscoping defect.'
    $subject=(Claims $before.access_token).sub
    $migration="$root/scripts/Migrate-AgentClientScopes.ps1"
    $realmJournal="$fixture/realm-only.json"
    $realmDry=& $migration -KeycloakBaseUrl $base -JournalPath $realmJournal -RealmOnly|ConvertFrom-Json
    Assert ($realmDry.dryRun -and $realmDry.clients -eq 0 -and -not(Test-Path $realmJournal)) 'Realm-only dry-run selected clients or wrote a journal.'
    $realmResult=& $migration -KeycloakBaseUrl $base -JournalPath $realmJournal -RealmOnly -Apply|ConvertFrom-Json
    Assert ($realmResult.applied -and $realmResult.clients -eq 0) 'Realm-only apply failed.'
    Assert ('agent:write' -in (Token 'agent:read').scope.Split(' ')) 'Realm-only migration changed a legacy client.'
    $realmRollback=& $migration -KeycloakBaseUrl $base -JournalPath $realmJournal -Rollback -Apply|ConvertFrom-Json
    Assert $realmRollback.rolledBack 'Realm-only rollback failed.'
    $journal="$fixture/journal.json"
    $dry=& $migration -KeycloakBaseUrl $base -JournalPath $journal -ClientId legacy-agent|ConvertFrom-Json
    Assert ($dry.dryRun -and $dry.clients -eq 1 -and -not(Test-Path $journal)) 'Dry-run mutated or selected the wrong clients.'
    $rejected=$false
    try{& $migration -KeycloakBaseUrl $base -JournalPath $journal -ClientId Legacy-Agent -Apply|Out-Null}catch{$rejected=$true}
    Assert ($rejected -and -not(Test-Path $journal)) 'Case-mismatched client selection was allowed to mutate realm state.'
    $result=& $migration -KeycloakBaseUrl $base -JournalPath $journal -ClientId legacy-agent -Apply|ConvertFrom-Json
    Assert $result.applied 'Apply did not complete.'
    $read=Token 'agent:read'
    Assert ($read.scope -eq 'agent:read') 'Read-only request retained write permission.'
    Assert ((Claims $read.access_token).sub -eq $subject) 'Agent subject changed.'
    Assert ('ewe-watch-api' -in @((Claims $read.access_token).aud)) 'API audience lost.'
    Assert ((Invoke-RestMethod "$admin/clients/$($client.id)/client-secret" -Headers $headers).value -eq $secret) 'Credential rotated.'
    $full=Token 'agent:read agent:write'
    Assert ('agent:write' -in $full.scope.Split(' ')) 'Write-capable client lost its permitted scope.'
    $withoutScopes=Token $null
    Assert ('agent:write' -notin @($withoutScopes.scope -split ' ')) 'Omitted token scope unexpectedly granted write.'
    $registration=@{client_name='new-read-only';grant_types=@('client_credentials');response_types=@();redirect_uris=@();token_endpoint_auth_method='client_secret_post';scope='agent:read'}
    $registered=Invoke-RestMethod "$base/realms/ewe-watch/clients-registrations/openid-connect" -Method Post -ContentType application/json -Body ($registration|ConvertTo-Json)
    $newRead=Token 'agent:read' $registered.client_id $registered.client_secret
    Assert ($newRead.scope -eq 'agent:read' -and 'ewe-watch-api' -in @((Claims $newRead.access_token).aud)) 'New read-only registration incompatible after migration.'
    $escalation=Invoke-WebRequest $tokenUrl -Method Post -Body @{grant_type='client_credentials';client_id=$registered.client_id;client_secret=$registered.client_secret;scope='agent:read agent:write'} -SkipHttpErrorCheck
    Assert ([int]$escalation.StatusCode -eq 400) 'Read-only client escalated its registered scope.'
    $rollback=& $migration -KeycloakBaseUrl $base -JournalPath $journal -Rollback -Apply|ConvertFrom-Json
    Assert $rollback.rolledBack 'Rollback did not complete.'
    $restored=Token 'agent:read'
    Assert ('agent:write' -in $restored.scope.Split(' ') -and (Claims $restored.access_token).sub -eq $subject) 'Original scope assignment/identity not restored.'
    $newReadAfterRollback=Token 'agent:read' $registered.client_id $registered.client_secret
    Assert ($newReadAfterRollback.scope -eq 'agent:read' -and 'ewe-watch-api' -in @((Claims $newReadAfterRollback.access_token).aud)) 'Rollback broke a newly registered client.'
    $repeat=& $migration -KeycloakBaseUrl $base -JournalPath "$fixture/reapply.json" -ClientId legacy-agent -Apply|ConvertFrom-Json
    Assert ($repeat.applied -and (Token 'agent:read').scope -eq 'agent:read') 'Apply after rollback failed.'
    $rejected=$false
    try{& $migration -KeycloakBaseUrl $base -JournalPath $journal -Rollback -Apply|Out-Null}catch{$rejected=$true}
    Assert ($rejected -and (Token 'agent:read').scope -eq 'agent:read') 'An old terminal journal undid the later migration.'
    'PASS: real Keycloak dry-run, apply, identity/credential preservation, new read-only registration, downscoping, escalation denial, rollback and reapply.'
} finally {
    $env:KEYCLOAK_ADMIN_TOKEN=$previousToken
    if($started){ & docker rm -f $name|Out-Null }
    $resolved=[IO.Path]::GetFullPath($fixture)
    if(-not $resolved.StartsWith([IO.Path]::GetTempPath(),[StringComparison]::OrdinalIgnoreCase)){throw 'Refusing unexpected cleanup path.'}
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
