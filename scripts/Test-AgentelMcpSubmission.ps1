#Requires -Version 7.4
<# Validates the form draft locally; never sends a submission or credentials. #>
[CmdletBinding()]
param(
    [string]$Path = (Join-Path $PSScriptRoot '../docs/agentel-mcp-submission.json'),
    [switch]$ReadyForSubmission
)
$ErrorActionPreference = 'Stop'
$draft=Get-Content -LiteralPath $Path -Raw -Encoding utf8|ConvertFrom-Json -AsHashtable
$required=@('name','maintainer','description','sourceUrl','serviceUrl','transport')
$optional=@('version','pricing','permissions','dataHandling','example')
if (-not $draft.copy -or -not ($draft.copy -is [collections.IDictionary])) { throw 'copy must be an object.' }
foreach ($name in $draft.copy.Keys) {
    if ($name -notin ($required+$optional)) { throw "Unknown form field: $name" }
    $value=$draft.copy[$name]
    if ($null -ne $value -and $value -isnot [string]) { throw "Form field $name must be text." }
    $maximum=if($name -eq 'description'){300}else{2000}
    if ($value.Length -gt $maximum) { throw "Form field $name exceeds $maximum characters." }
}
foreach ($name in $required) {
    if ([string]::IsNullOrWhiteSpace($draft.copy[$name])) { throw "Required form field missing: $name" }
}
foreach ($name in @('sourceUrl','serviceUrl')) {
    $uri=$null
    if (-not [uri]::TryCreate($draft.copy[$name],[UriKind]::Absolute,[ref]$uri) -or $uri.Scheme -ne 'https' -or $uri.UserInfo) { throw "$name must be an absolute HTTPS URL without credentials." }
}
if ($draft.trap) { throw 'The form honeypot must be empty.' }
$pending=[Collections.Generic.List[string]]::new()
if (-not $draft.contactEmail) { $pending.Add('Operator contact email') }
else {
    $address=$null
    if ($draft.contactEmail.Length -gt 254 -or -not [Net.Mail.MailAddress]::TryCreate($draft.contactEmail,[ref]$address) -or $address.Address -ne $draft.contactEmail) { throw 'Invalid contact email.' }
}
if ($draft.consent -isnot [bool]) { throw 'consent must be a JSON boolean.' }
if (-not $draft.consent) { $pending.Add('Explicit publication consent') }
if ($ReadyForSubmission -and $pending.Count) { throw ('Draft is not ready: '+($pending -join '; ')) }
@{validDraft=$true;readyForSubmission=($pending.Count -eq 0);pending=@($pending.ToArray());networkRequestsSent=0}|ConvertTo-Json
