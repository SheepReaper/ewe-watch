#Requires -Version 7.4
# Local form-boundary checks. No HTTP requests or publication.
$ErrorActionPreference='Stop'
$root=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$validator="$root/scripts/Test-AgentelMcpSubmission.ps1"
$fixture=[IO.Directory]::CreateTempSubdirectory('ewewatch-agentel-form-').FullName
function Assert($Condition,$Message){if(-not $Condition){throw $Message}}
function Rejects($Draft,[switch]$Ready){
    $Draft|ConvertTo-Json -Depth 10|Set-Content "$fixture/input.json" -Encoding utf8
    $rejected=$false
    try{& $validator -Path "$fixture/input.json" -ReadyForSubmission:$Ready|Out-Null}catch{$rejected=$true}
    Assert $rejected 'Expected invalid/unapproved submission to be rejected.'
}
try{
    $draft=Get-Content "$root/docs/agentel-mcp-submission.json" -Raw -Encoding utf8|ConvertFrom-Json -AsHashtable
    $result=& $validator|ConvertFrom-Json
    Assert ($result.validDraft -and -not $result.readyForSubmission -and $result.networkRequestsSent -eq 0) 'Draft validation changed publication state.'
    Rejects $draft -Ready
    $draft.contactEmail='operator@example.com'
    $draft.consent=$true
    $draft|ConvertTo-Json -Depth 10|Set-Content "$fixture/input.json" -Encoding utf8
    $ready=& $validator -Path "$fixture/input.json" -ReadyForSubmission|ConvertFrom-Json
    Assert ($ready.readyForSubmission -and $ready.networkRequestsSent -eq 0) 'Complete local draft did not validate.'
    $draft.copy.description='x'*301
    Rejects $draft
    $draft.copy.description='Valid description'
    $draft.copy.serviceUrl='https://secret@example.com/mcp'
    Rejects $draft
    $draft.copy.serviceUrl='https://example.com/mcp'
    $draft.trap='accidental honeypot value'
    Rejects $draft
    $draft.trap=''
    $draft.consent='true'
    Rejects $draft -Ready
    'PASS: draft/approval separation, length limits, credential-free URLs, honeypot and consent validation; zero network requests.'
}finally{
    $resolved=[IO.Path]::GetFullPath($fixture)
    if(-not $resolved.StartsWith([IO.Path]::GetTempPath(),[StringComparison]::OrdinalIgnoreCase)){throw 'Refusing unexpected cleanup path.'}
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
