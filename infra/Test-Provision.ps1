# Tests DeployChecks.ps1 and the deploy part of Provision.ps1 with stand-ins for az, dotnet, npm,
# the web request and the clock. Nothing reaches Azure.
#
#   pwsh ./infra/Test-Provision.ps1
#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'DeployChecks.ps1')

$Failures = [System.Collections.Generic.List[string]]::new()
function Assert { param([string] $Name, [bool] $Ok, [string] $Detail = '') if (-not $Ok) { $Failures.Add("FAILED: $Name $Detail") } }

# With no PATH, a command without a stand-in fails instead of running the real one.
$savedPath = $env:PATH
$env:PATH = ''

# What the stand-ins answer, and what was asked of them. Reset-Fake runs before every case.
$Fake = @{}
function Reset-Fake {
    param([object[]] $Answers)
    $Fake.Answers   = $Answers
    $Fake.Asked     = 0
    $Fake.Now       = [datetime]::new(2030, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
    $Fake.Calls     = [System.Collections.Generic.List[string]]::new()
    $Fake.BuildId   = 'new.1.1'
    $Fake.Framework = 'net11.0'
    $Fake.Runtime   = 'dotnet|11'
    $Fake.AppExists = $true
    $Fake.Stamp     = $true
    $Fake.StartFails = $false
    $Fake.Secrets    = 'Jwt--SigningKey', 'ConnectionStrings--WidgetWorks'
    $Fake.Stored     = 'Host=db.example.test;Password=replace-me-pw;SSL Mode=VerifyFull'
    $Fake.Npm        = [System.Collections.Generic.List[string]]::new()
}

function Get-Date { $Fake.Now }
function Start-Sleep { $Fake.Now = $Fake.Now.AddSeconds($args[-1]) }

# Each request takes the next answer, and the last one repeats. An answer is "<status> <body>", NEW in
# it becomes the id being waited for, and status 000 throws, as when nothing answers.
function Invoke-WebRequest {
    $Fake.Calls.Add('web request')
    $answer = $Fake.Answers[[Math]::Min($Fake.Asked, $Fake.Answers.Count - 1)]
    $Fake.Asked++
    if ($answer -is [System.Exception]) { throw $answer }
    $code, $body = $answer -split ' ', 2
    [pscustomobject]@{ StatusCode = [int] $code; Content = $body.Replace('NEW', $Fake.BuildId) }
}

function az {
    $line = "az $args"
    $Fake.Calls.Add($line)
    $global:LASTEXITCODE = 0
    switch -Wildcard ($line) {
        'az account show --query id*'     { '00000000-0000-0000-0000-000000000000' }
        'az ad signed-in-user show*'      { 'me' }
        'az role assignment list*'        { '1' }
        'az keyvault show*vaultUri*'      { 'https://vault.example.test/' }
        'az keyvault secret list*'        { if ($null -eq $Fake.Secrets) { $global:LASTEXITCODE = 1 } else { $Fake.Secrets } }
        'az keyvault secret show*'        { if ($null -eq $Fake.Stored) { $global:LASTEXITCODE = 3 } else { $Fake.Stored } }
        'az webapp config show*'          { $Fake.Runtime }
        'az webapp show*defaultHostName*' { 'app.example.test' }
        'az webapp show*--output none'    { if (-not $Fake.AppExists) { $global:LASTEXITCODE = 3 } }
        'az webapp start*'                { if ($Fake.StartFails) { $global:LASTEXITCODE = 1 } }
    }
}

function dotnet {
    $Fake.Calls.Add("dotnet $args")
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'msbuild') { return $Fake.Framework }
    $out = $args[[array]::IndexOf($args, '-o') + 1]
    $Fake.BuildId = "$($args -like '-p:SourceRevisionId=*')".Split('=')[1]
    $null = New-Item -ItemType Directory $out
    Set-Content (Join-Path $out 'WidgetWorks.WebApi.dll') "1.0.0+$($Fake.Stamp ? $Fake.BuildId : 'lost')"
    Set-Content (Join-Path $out 'appsettings.json') '{}'
}

# The SPA comes after the health check. Failing the build ends the run before it writes to web/dist.
function npm {
    $Fake.Calls.Add('npm')
    $Fake.Npm.Add("$args")
    $global:LASTEXITCODE = $args -contains 'ci' ? 0 : 1
}

function npx { $Fake.Calls.Add("npx $args [token $env:SWA_CLI_DEPLOYMENT_TOKEN]"); $global:LASTEXITCODE = 0 }

$New      = '200 {"status":"ok","build":"NEW"}'
$Old      = '200 {"status":"ok","build":"old.1.1","note":"secret-body"}'
$NewBad   = '503 {"status":"unhealthy","build":"NEW","detail":"secret-body"}'
$OldBad   = '503 {"status":"unhealthy","build":"old.1.1"}'
$Azure503 = '503 '
$Nothing  = [System.Net.Http.HttpRequestException]::new('refused')
$TimedOut = [System.Threading.Tasks.TaskCanceledException]::new('timed out')

# ------------------------------------------------------------- version check --
foreach ($case in @(
        @('dotnet|11', '11.0'), @('dotnet|11.0', '11.0'), @('DOTNETCORE|10.0', '10.0'), @('dotnet|1', '1.0'))) {
    Assert "web app version of $($case[0])" ((Get-WebAppVersion $case[0]) -ceq $case[1])
}
Assert 'framework version' ((Get-FrameworkVersion 'net11.0') -ceq '11.0')

function Assert-Throws { param($Name, [scriptblock] $Block)
    $message = ''
    try { & $Block } catch { $message = "$_" }   # the message is what is checked on the next line
    Assert $Name ($message -like 'Cannot read a .NET version*') "got '$message'"
}
foreach ($bad in '', 'NODE|22-lts', "dotnet|11`n", 'dotnet|11|12') { Assert-Throws "web app runtime '$bad'" { Get-WebAppVersion $bad } }
foreach ($bad in '', "net11.0`n", 'netstandard2.0') { Assert-Throws "framework '$bad'" { Get-FrameworkVersion $bad } }

# ------------------------------------------------------------------- waiting --
# With these times it asks at 0, 5, 10, 15 and 20 seconds: five answers before the deadline.
function Assert-Wait { param($Name, $Want, [object[]] $Answers)
    Reset-Fake $Answers
    $output = Wait-ForBuild -Url 'https://example.test/health' -BuildId 'new.1.1' -WaitSeconds 20 -PollSeconds 5 *>&1
    Assert $Name ("$($output | Select-Object -Last 1)" -ceq $Want) "wanted $Want, got: $output"
    Assert "$Name (body not printed)" ("$output" -notlike '*secret-body*')
}
Assert-Wait 'new build answers at once' Healthy $New
Assert-Wait 'old build, then new' Healthy $Old, $Old, $New
Assert-Wait 'old build for ever' EarlierBuild $Old
Assert-Wait 'old build, then new one unhealthy' Unhealthy $Old, $NewBad
Assert-Wait 'old build, then nothing starts' NoAnswer $Old, $Nothing, $Azure503
Assert-Wait 'another build whose id starts the same' EarlierBuild '200 {"status":"ok","build":"new.1.10"}'
Assert-Wait 'one lost answer at the deadline' EarlierBuild $Old, $Old, $Old, $Old, $Nothing, $Old
Assert-Wait 'Azure 503 during the swap' Healthy $Azure503, $Nothing, $New
Assert-Wait 'old build unhealthy, new one well' Healthy $OldBad, $New
Assert-Wait 'Azure 503 for ever' NoAnswer $Azure503
Assert-Wait 'nothing answers' NoAnswer $Nothing
Assert-Wait 'every request times out' NoAnswer $TimedOut
Assert-Wait 'stopped app' NoAnswer '403 stopped'

# A fault in the script itself must not be taken for an app that does not answer.
Reset-Fake ([System.InvalidOperationException]::new('a bug'))
$message = ''
try { $null = Wait-ForBuild -Url 'x' -BuildId 'new.1.1' 6>$null } catch { $message = "$_" }   # checked on the next line
Assert 'unexpected exception is not swallowed' ($message -eq 'a bug') "got '$message'"

# ------------------------------------------------------------ certificate check --
foreach ($good in 'SSL Mode=VerifyFull', 'sslmode=verifyfull', 'SSL Mode=VerifyFull;Timeout=30') {
    Assert "accepted: $good" ((Test-VerifiesServer "Host=db.example.test;Password=replace-me-pw;$good") -eq $true)
}
# Require encrypts but accepts any certificate, with or without Trust Server Certificate.
foreach ($bad in 'Host=db.example.test', 'Host=db.example.test;SSL Mode=Require', 'Host=db.example.test;SSL Mode=VerifyCA',
    'Host=db.example.test;SSL Mode=Require;Trust Server Certificate=true', 'postgresql://user@db.example.test/shop?sslmode=verify-full',
    "Host=db.example.test;Password='replace-me;SSL Mode=VerifyFull'", '') {
    Assert "refused: $bad" ((Test-VerifiesServer $bad) -eq $false)
}

# --------------------------------------------------------------- site upload --
Reset-Fake $New
Publish-Site -Folder './web/dist' -Token 'invented-token'
$upload = "$($Fake.Calls)"
Assert 'site upload: exact version' ($upload -cmatch '\Anpx --yes @azure/static-web-apps-cli@[0-9]+\.[0-9]+\.[0-9]+ deploy \./web/dist ') $upload
Assert 'site upload: token in the environment only' ($upload -like '* `[token invented-token`]' -and ($upload -split 'invented-token').Count -eq 2) $upload
Assert 'site upload: token removed afterwards' (-not (Test-Path Env:SWA_CLI_DEPLOYMENT_TOKEN))

# ------------------------------------------------------------- Provision.ps1 --
# The caller calls Reset-Fake first, and can then change what is answered.
function Invoke-Provision {
    param([hashtable] $With = @{ SkipInfra = $true })
    $output = & (Join-Path $PSScriptRoot 'Provision.ps1') @With *>&1 | Out-String
    Assert 'the body of /health is never printed' ($output -notlike '*secret-body*')
    # The runtime of an existing web app is for a person to change.
    Assert 'the runtime is never changed' (-not (Test-Called 'az *linux-fx-version*'))
    return $output
}
function Test-Called { param([string] $Pattern) return [bool] ($Fake.Calls -like $Pattern) }

Reset-Fake $Old, $New
$output = Invoke-Provision
Assert 'healthy: goes on to the SPA' (Test-Called 'npm') $output
Assert 'healthy: not stopped' (-not (Test-Called 'az webapp stop*'))
Assert 'healthy: usable build id' ($Fake.BuildId -cmatch '\A[0-9A-Za-z.-]+\z') $Fake.BuildId
Assert 'healthy: our own check decides' (Test-Called 'az webapp deploy*--track-status false*')
$order = $Fake.Calls | Where-Object { $_ -match '^(az webapp (config show|deploy|start)|web request)' } |
    ForEach-Object { $Matches[1] } | Select-Object -Unique
Assert 'healthy: order' (($order -join ',') -eq 'az webapp config show,az webapp deploy,az webapp start,web request') ($order -join ',')
$firstId = $Fake.BuildId
Assert 'healthy: installs the locked packages, then builds' (($Fake.Npm -join ' | ') -like '--prefix web ci* | --prefix web run build') ($Fake.Npm -join ' | ')

Reset-Fake $Old
$output = Invoke-Provision
Assert 'earlier build healthy: fails' ($LASTEXITCODE -eq 1 -and -not (Test-Called 'npm')) $output
Assert 'earlier build healthy: not stopped' (-not (Test-Called 'az webapp stop*'))
Assert 'two runs, two build ids' ($Fake.BuildId -ne $firstId)

foreach ($case in @(@($NewBad, '*could not prepare its database*'), @($Azure503, '*could not start, or*'))) {
    Reset-Fake $case[0]
    $output = Invoke-Provision
    Assert "stopped after $($case[0])" ((Test-Called 'az webapp stop*') -and -not (Test-Called 'npm')) $output
    Assert "reason after $($case[0])" ($output -like $case[1]) $output
}

Reset-Fake $New
$Fake.StartFails = $true
$output = Invoke-Provision
Assert 'start refused: health decides' ((Test-Called 'npm') -and -not (Test-Called 'az webapp stop*')) $output

Reset-Fake $New
$Fake.Stamp = $false
$output = Invoke-Provision
Assert 'dll without the build id' ($output -like '*does not carry build id*' -and -not (Test-Called 'az webapp deploy*')) $output

# An existing web app on another version, on both routes to the deploy.
foreach ($with in @{ SkipInfra = $true }, @{}) {
    Reset-Fake $New
    $Fake.Runtime = 'DOTNETCORE|10.0'
    $output = Invoke-Provision $with
    Assert 'mismatch: fails, naming both' ($LASTEXITCODE -eq 1 -and $output -like '*targets .NET 11.0*runs .NET 10.0*') $output
    Assert 'mismatch: says what to run' ($output -like '*--linux-fx-version*dotnet|11*') $output
    Assert 'mismatch: nothing published or deployed' (-not (Test-Called 'dotnet publish*') -and -not (Test-Called 'az webapp deploy*'))
    Assert 'mismatch: existing app not created or stopped' (-not (Test-Called 'az webapp create*') -and -not (Test-Called 'az webapp stop*'))
}

# The runtime of a new web app follows the project. net12.0 shows that it is not written down here.
Reset-Fake $New
$Fake.AppExists = $false
$Fake.Framework = 'net12.0'
$Fake.Runtime   = 'dotnet|12'
$output = Invoke-Provision @{}
Assert 'new app: runtime from the project' (Test-Called 'az webapp create*--runtime dotnet:12*') $output
Assert 'new app: deployed' ((Test-Called 'az webapp deploy*') -and (Test-Called 'npm')) $output

Reset-Fake $New
$Fake.Framework = 'net12.0'
$output = Invoke-Provision @{ WhatIf = $true }
Assert 'WhatIf: shows the derived runtime, changes nothing' ($output -like '*dotnet:12*' -and -not (Test-Called 'az * create *') -and -not (Test-Called 'az webapp*')) $output

# Publishing with a password stays off, on a new app and on one that exists, and before anything ships.
foreach ($exists in $true, $false) {
    Reset-Fake $New
    $Fake.AppExists = $exists
    $output = Invoke-Provision @{}
    foreach ($channel in 'scm', 'ftp') {
        Assert "$channel password publishing off (app exists: $exists)" (Test-Called "az resource update*--name $channel *--resource-type basicPublishingCredentialsPolicies --parent sites/widgetworks-api-000000 --set properties.allow=false*") $output
    }
    Assert 'remote debugging off' (Test-Called 'az webapp config set*--remote-debugging-enabled false*') $output
    $order = $Fake.Calls | Where-Object { $_ -match '^az (resource update|webapp deploy)' } | ForEach-Object { $Matches[1] } | Select-Object -Unique
    Assert 'hardened before the deploy' (($order -join ',') -eq 'resource update,webapp deploy') ($order -join ',')
}

# A connection string that would accept any certificate never reaches the vault, or the screen.
$savedString = $env:WW_NEON_CONNECTION_STRING
foreach ($case in @(@('SSL Mode=Require;Trust Server Certificate=true', $false), @('SSL Mode=VerifyFull', $true))) {
    Reset-Fake $New
    $Fake.Secrets = @('Jwt--SigningKey')
    $env:WW_NEON_CONNECTION_STRING = "Host=db.example.test;Password=replace-me-pw;Timeout=30;$($case[0])"
    $output = Invoke-Provision @{ SkipDeploy = $true }
    Assert "stored: $($case[0])" ((Test-Called 'az keyvault secret set*ConnectionStrings--WidgetWorks*') -eq $case[1]) $output
    Assert "exit code: $($case[0])" (($LASTEXITCODE -eq 0) -eq $case[1]) $output
    Assert 'the connection string is never printed' ($output -notlike '*replace-me-pw*')
}

# A vault that does not answer is not an empty one: nothing in it is written over.
Reset-Fake $New
$Fake.Secrets = $null
$env:WW_NEON_CONNECTION_STRING = 'Host=db.example.test;Password=replace-me-pw;Timeout=30;SSL Mode=VerifyFull'
$output = Invoke-Provision @{}
Assert 'secrets not listed: stops' ($LASTEXITCODE -eq 1 -and $output -like '*Could not list the secrets*') $output
Assert 'secrets not listed: nothing stored or deployed' (-not (Test-Called 'az keyvault secret set*') -and -not (Test-Called 'az webapp deploy*')) $output
$env:WW_NEON_CONNECTION_STRING = $savedString

# One that is already in the vault meets the same rule before anything is deployed, and is left as it is.
foreach ($case in @(@('Require', $false), @('VerifyFull', $true), @($null, $false))) {
    Reset-Fake $New
    $Fake.Stored = $null -eq $case[0] ? $null : "Host=db.example.test;Password=replace-me-pw;SSL Mode=$($case[0])"
    $output = Invoke-Provision @{}
    $name = "already stored: $($case[0] ?? 'unreadable')"
    Assert "$name, deployed" ((Test-Called 'az webapp deploy*') -eq $case[1]) $output
    Assert "$name, says why it stopped" (($output -like '*SSL Mode*Nothing was changed*' -or $output -like '*could not be read*') -ne $case[1]) $output
    Assert "$name, not replaced" (-not (Test-Called 'az keyvault secret set*ConnectionStrings*')) $output
    Assert "$name, never printed" ($output -notlike '*replace-me-pw*')
}

$env:PATH = $savedPath
if ($Failures.Count -gt 0) {
    $Failures | ForEach-Object { Write-Host $_ -ForegroundColor Red }
    exit 1
}
Write-Host 'Provision.ps1 and DeployChecks.ps1: all cases passed'
exit 0
