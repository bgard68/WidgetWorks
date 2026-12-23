<#
.SYNOPSIS
    Provisions the WidgetWorks stack on Azure free tiers and deploys it.

.DESCRIPTION
    Creates a resource group, Key Vault, Linux App Service plan (F1 Free) and web app, wires the
    web app's managed identity to the vault, publishes a RELEASE build of the API, and deploys the
    SPA to a Free Static Web App.

    Every value is QUERIED, never hard-coded: subscription id, the managed identity's principal id,
    the vault URI, the API hostname, the Static Web App hostname and its deployment token all come
    from `az ... --query`. The script is idempotent — re-running converges rather than erroring.

    Three things it is deliberate about:

      * It never deploys the repository. The API is published to a scratch directory outside the
        repo and AUDITED before packaging; any .cs, .csproj, .env, .sln, compose file or
        src/web/tests/docs/.git directory in the output aborts the run. A zip taken from the repo
        root would serve source, .env and git history out of wwwroot.

      * It builds Release, not Debug, and asserts the app dll and appsettings.json are present
        before shipping — a publish that silently produced nothing would otherwise deploy an empty
        site.

      * It watches the first boot and STOPS the app if it comes back unhealthy. On the F1 tier a
        crash-looping app burns the 60 CPU-minutes/day allowance in silence; a stopped app burns
        nothing. (The API itself also degrades to a 503 rather than exiting — see MigrationRunner.)
        Only the build it just published counts as healthy. If an earlier build is still answering
        and is well, the script fails but leaves the site running.

    Before it deploys, it also compares the .NET version the app targets with the one the web app
    runs, and stops if they differ. It never changes the runtime of an existing web app.

.PARAMETER WhatIf
    Print the planned configuration and exit without creating anything.

.EXAMPLE
    ./infra/Provision.ps1 -WhatIf
    ./infra/Provision.ps1
    ./infra/Provision.ps1 -SkipInfra        # redeploy code only
#>
# Windows PowerShell 5.1 lacks what the health check uses, so it would stop a healthy app.
#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Project        = 'widgetworks',
    [string] $Location       = 'centralus',
    [string] $ResourceGroup  = 'rg-widgetworks',
    [string] $Sku            = 'F1',
    [string] $SwaLocation    = 'eastus2',      # Static Web Apps runs in a subset of regions
    [string] $GoogleClientId = '',             # public OAuth client id; blank hides the button
    [switch] $SkipInfra,
    [switch] $SkipSecrets,
    [switch] $SkipDeploy,
    [switch] $WhatIf
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

function Write-Step { param($m) Write-Host "`n==> $m" -ForegroundColor Cyan }
function Write-Ok   { param($m) Write-Host "  OK  $m"  -ForegroundColor Green }
function Write-Warn { param($m) Write-Host "  !   $m"  -ForegroundColor Yellow }
function Stop-With  { param($m) Write-Host "  X   $m"  -ForegroundColor Red; Pop-Location; exit 1 }

. (Join-Path $PSScriptRoot 'DeployChecks.ps1')

# Applies app settings from a JSON file rather than as --settings arguments.
# On Windows az runs through a cmd batch shim, and a value containing parentheses — every
# @Microsoft.KeyVault(SecretUri=...) reference — makes batch treat them as syntax and fail with
# "Jwt__SigningKey was unexpected at this time". A file sidesteps shell quoting entirely.
function Set-AppSettings {
    param([hashtable] $Settings, [string] $App, [string] $Group)
    $file = Join-Path ([System.IO.Path]::GetTempPath()) "ww-settings-$([guid]::NewGuid()).json"
    try {
        $payload = @($Settings.GetEnumerator() | ForEach-Object { @{ name = $_.Key; value = $_.Value } })
        # -Compress and an explicit array keep the shape az expects: [{name,value},...]
        [System.IO.File]::WriteAllText($file, (ConvertTo-Json -InputObject $payload -Depth 4))
        $out = & az webapp config appsettings set --name $App --resource-group $Group --settings "@$file" --output none 2>&1
        if ($LASTEXITCODE -ne 0) { Stop-With "app settings failed`n$out" }
    }
    finally { if (Test-Path $file) { Remove-Item -LiteralPath $file -Force } }
}

# Runs az and fails loudly instead of silently continuing with an empty value.
# No param block on purpose: a declared parameter turns this into an advanced function, whose
# common parameters then swallow az's own short switches (-o binds to -OutVariable). Everything
# lands in the automatic $args and is splatted through untouched.
function Invoke-Az {
    $out = & az @args 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-With "az $($args -join ' ')`n$out" }
    return $out
}

# ---------------------------------------------------------------- preflight --
Write-Step 'Preflight'
foreach ($tool in 'az', 'dotnet', 'npm') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { Stop-With "$tool not found on PATH." }
}
try { $null = & az account show 2>&1; if ($LASTEXITCODE -ne 0) { throw } }
catch { Stop-With "Not signed in. Run: az login" }

$SubscriptionId = (Invoke-Az account show --query id -o tsv)
$Suffix         = $SubscriptionId.Substring(0, 6)
$VaultName      = "$Project-kv-$Suffix"        # vault names are globally unique
$AppName        = "$Project-api-$Suffix"       # app names are globally unique
$PlanName       = "plan-$Project-free"
$SwaName        = "$Project-web"

# Directory.Build.props is the one place that sets the .NET version. Asking the build for it gives
# the version that will really be published.
$ApiProject      = 'src/WidgetWorks.WebApi/WidgetWorks.WebApi.csproj'
$TargetFramework = "$(& dotnet msbuild $ApiProject '-getProperty:TargetFramework')".Trim()
if ($LASTEXITCODE -ne 0) { Stop-With 'Could not read the target framework of the API.' }
$AppVersion = Get-FrameworkVersion $TargetFramework
$Runtime    = "dotnet:$(([version] $AppVersion).Major)"   # Azure's spelling from .NET 11 on

Write-Host @"

Planned deployment
------------------------------------------------------------
  Subscription    : $SubscriptionId
  Resource group  : $ResourceGroup ($Location)
  Key Vault       : $VaultName
  App Service     : $AppName  (plan $PlanName, $Sku Linux, $Runtime)
  Static Web App  : $SwaName  ($SwaLocation, Free)
  Google client id: $(if ($GoogleClientId) { 'set' } else { '(blank - sign-in hidden)' })
------------------------------------------------------------
"@

if ($WhatIf) { Write-Ok 'WhatIf - nothing created.'; Pop-Location; exit 0 }

# --------------------------------------------------------------- 1. group ----
if (-not $SkipInfra) {
    Write-Step "Resource group '$ResourceGroup'"
    Invoke-Az group create --name $ResourceGroup --location $Location --output none | Out-Null
    Write-Ok 'Ready'

    # ------------------------------------------------------------ 2. vault --
    # RBAC rather than legacy access policies, and purge protection so a mistake inside the
    # retention window cannot destroy the secrets outright.
    # `az keyvault create` errors on an existing vault rather than upserting, so check first —
    # otherwise a second run of this script dies here instead of converging.
    Write-Step "Key Vault '$VaultName'"
    $null = & az keyvault show --name $VaultName --resource-group $ResourceGroup --output none 2>&1
    if ($LASTEXITCODE -ne 0) {
        Invoke-Az keyvault create --name $VaultName --resource-group $ResourceGroup --location $Location `
            --enable-rbac-authorization true --enable-purge-protection true --retention-days 90 `
            --output none | Out-Null
    } else {
        Write-Host '  (already exists)'
    }
    $VaultId  = (Invoke-Az keyvault show --name $VaultName --query id -o tsv)
    $VaultUri = ((Invoke-Az keyvault show --name $VaultName --query properties.vaultUri -o tsv)).TrimEnd('/')

    # Grant the operator Secrets Officer so the secret writes below can succeed: Contributor on
    # the vault does not include reading or writing secret VALUES under RBAC.
    #
    # 'signed-in-user' only resolves for a human. Run as a service principal it returns nothing,
    # and the previous version passed that empty id straight into the role assignment with its
    # failure swallowed by '2>&1 | Out-Null' -- so the grant silently did not happen and the
    # script failed later, at the secret writes, pointing at the wrong thing. Resolve the caller
    # whichever kind it is, and if the grant cannot be made, say so here rather than three steps
    # downstream.
    $Me = & az ad signed-in-user show --query id -o tsv 2>$null
    $PrincipalType = 'User'
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($Me)) {
        # Service principal (CI): fall back to the identity the CLI is actually authenticated as.
        $Me = & az account show --query user.name -o tsv 2>$null
        if (-not [string]::IsNullOrWhiteSpace($Me)) {
            $Me = & az ad sp show --id $Me --query id -o tsv 2>$null
        }
        $PrincipalType = 'ServicePrincipal'
    }
    if ([string]::IsNullOrWhiteSpace($Me)) {
        throw "Could not resolve the caller's object id, so 'Key Vault Secrets Officer' cannot be granted on $VaultName. Grant it manually and re-run with -SkipInfra, or sign in as a user."
    }
    & az role assignment create --role 'Key Vault Secrets Officer' --assignee-object-id $Me `
        --assignee-principal-type $PrincipalType --scope $VaultId --output none 2>&1 | Out-Null
    # Role assignment is idempotent-ish: it returns non-zero when the assignment already exists.
    # Verify the end state instead of trusting the exit code either way.
    $hasRole = & az role assignment list --assignee $Me --scope $VaultId `
        --query "[?roleDefinitionName=='Key Vault Secrets Officer'] | length(@)" -o tsv 2>$null
    if ($hasRole -eq '0' -or [string]::IsNullOrWhiteSpace($hasRole)) {
        throw "'Key Vault Secrets Officer' is not present on $VaultName for $Me. The secret writes below would fail; grant it and re-run."
    }
    Write-Ok "Vault ready (RBAC, purge protection, $PrincipalType has Secrets Officer)"

    # ---------------------------------------------------------- 3. secrets --
    # Written from a temp file so no value reaches the command line or shell history.
    $secretFile = Join-Path ([System.IO.Path]::GetTempPath()) "ww-$([guid]::NewGuid()).tmp"
    try {
        $existing = (& az keyvault secret list --vault-name $VaultName --query "[].name" -o tsv 2>$null)
        # No answer is not an empty vault. Taken for one, the secrets in use would be written over.
        if ($LASTEXITCODE -ne 0 -and -not $SkipSecrets) { Stop-With 'Could not list the secrets in the vault. Nothing was stored.' }

        if ($SkipSecrets) {
            Write-Warn 'SkipSecrets - not writing Jwt--SigningKey.'
        }
        elseif ($existing -notcontains 'Jwt--SigningKey') {
            Write-Step 'Generating Jwt--SigningKey'
            # GetBytes on an instance, not the static Fill(): Fill() is .NET Core only and
            # Windows PowerShell 5.1 runs on .NET Framework, where it does not exist.
            $bytes = New-Object byte[] 48
            $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
            try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
            [System.IO.File]::WriteAllText($secretFile, [Convert]::ToBase64String($bytes))
            Invoke-Az keyvault secret set --vault-name $VaultName --name 'Jwt--SigningKey' `
                --file $secretFile --output none | Out-Null
            Write-Ok 'Stored (never displayed)'
        } else { Write-Ok 'Jwt--SigningKey already present' }

        if ($SkipSecrets) {
            Write-Warn 'SkipSecrets - the vault may be missing secrets; the app will report 503 until they exist.'
        }
        elseif ($existing -notcontains 'ConnectionStrings--WidgetWorks') {
            Write-Step 'ConnectionStrings--WidgetWorks'
            # An env var makes this runnable unattended (CI, or a non-interactive shell); otherwise
            # prompt, so the value is never an argument and never reaches shell history either way.
            $plain = $env:WW_NEON_CONNECTION_STRING
            if ([string]::IsNullOrWhiteSpace($plain)) {
                Write-Host '  Paste the Neon connection string (input hidden), or set WW_NEON_CONNECTION_STRING and re-run.'
                # Listed as keys rather than one line: a full connection-string example here
                # trips the repo's own gitleaks rule, and this file is exactly where a real one
                # could be pasted by mistake, so the rule should stay sharp for it.
                Write-Host '  Keys, semicolon-separated: Host / Database / Username / Password /'
                Write-Host '  SSL Mode=VerifyFull / Timeout=30 / Command Timeout=60'
                $secure = Read-Host -AsSecureString '  Connection string'
                $plain  = [System.Net.NetworkCredential]::new('', $secure).Password
            }
            if ([string]::IsNullOrWhiteSpace($plain)) { Stop-With 'Empty connection string.' }
            # The API reaches Neon over the public internet, so it has to check who is answering.
            if (-not (Test-VerifiesServer $plain)) {
                Stop-With 'The connection string needs SSL Mode=VerifyFull, written as Key=Value pairs and not as a postgresql:// URL. Nothing was stored.'
            }
            # Timeouts keep a cold Neon wake from failing DbUp and parking the app unhealthy.
            if ($plain -notmatch 'Timeout') { Write-Warn 'No Timeout= present; a cold Neon start may fail the first boot.' }
            [System.IO.File]::WriteAllText($secretFile, $plain)
            Invoke-Az keyvault secret set --vault-name $VaultName --name 'ConnectionStrings--WidgetWorks' `
                --file $secretFile --output none | Out-Null
            Remove-Variable plain
            Write-Ok 'Stored'
        }
        else {
            # One stored before the rule above existed can still break it. Never printed, and not
            # replaced here: the live site uses it, so changing it is for a person to do and to check.
            $stored = (& az keyvault secret show --vault-name $VaultName --name 'ConnectionStrings--WidgetWorks' `
                --query value -o tsv 2>$null) -join ''
            if ($LASTEXITCODE -ne 0) { Stop-With 'ConnectionStrings--WidgetWorks is in the vault but could not be read, so its SSL Mode is not checked.' }
            $verifies = Test-VerifiesServer $stored
            Remove-Variable stored
            if (-not $verifies) {
                Stop-With 'The stored connection string does not have SSL Mode=VerifyFull. See "Replacing the connection string" in docs/handbook/10-deploy-azure-free.md. Nothing was changed in it.'
            }
            Write-Ok 'ConnectionStrings--WidgetWorks already present, with SSL Mode=VerifyFull'
        }
    }
    finally {
        if (Test-Path $secretFile) { Remove-Item $secretFile -Force }
    }

    # ------------------------------------------------------ 4. plan + app ----
    Write-Step "App Service plan '$PlanName' ($Sku Linux)"
    $null = & az appservice plan show --name $PlanName --resource-group $ResourceGroup --output none 2>&1
    if ($LASTEXITCODE -ne 0) {
        Invoke-Az appservice plan create --name $PlanName --resource-group $ResourceGroup `
            --location $Location --is-linux --sku $Sku --output none | Out-Null
    } else { Write-Host '  (already exists)' }

    Write-Step "Web app '$AppName'"
    $null = & az webapp show --name $AppName --resource-group $ResourceGroup --output none 2>&1
    if ($LASTEXITCODE -ne 0) {
        Invoke-Az webapp create --name $AppName --resource-group $ResourceGroup --plan $PlanName `
            --runtime $Runtime --output none | Out-Null
    } else { Write-Host '  (already exists)' }

    # https only, TLS 1.2, and FTPS off - the plaintext publish channel is the most-missed hole.
    Invoke-Az webapp update --name $AppName --resource-group $ResourceGroup --https-only true --output none | Out-Null
    Invoke-Az webapp config set --name $AppName --resource-group $ResourceGroup `
        --min-tls-version 1.2 --ftps-state Disabled --http20-enabled true `
        --remote-debugging-enabled false --output none | Out-Null
    # No publishing with a username and password: deploys sign in to Azure instead. Set here because
    # an app created without it gets whatever Azure's default is.
    foreach ($channel in 'scm', 'ftp') {
        Invoke-Az resource update --resource-group $ResourceGroup --name $channel --namespace Microsoft.Web `
            --resource-type basicPublishingCredentialsPolicies --parent "sites/$AppName" `
            --set properties.allow=false --output none | Out-Null
    }
    Write-Ok 'Created and hardened'

    # -------------------------------------------------- 5. identity + RBAC ---
    Write-Step 'Managed identity to Key Vault'
    $PrincipalId = (Invoke-Az webapp identity assign --name $AppName --resource-group $ResourceGroup `
        --query principalId -o tsv)
    & az role assignment create --role 'Key Vault Secrets User' --assignee-object-id $PrincipalId `
        --assignee-principal-type ServicePrincipal --scope $VaultId --output none 2>&1 | Out-Null
    Write-Ok "Granted Key Vault Secrets User (read-only) to $PrincipalId"

    # ------------------------------------------------------ 6. app settings --
    # Secrets are references resolved at runtime by the identity above; nothing secret is stored here.
    Write-Step 'App settings'
    Set-AppSettings -App $AppName -Group $ResourceGroup -Settings @{
        'ASPNETCORE_ENVIRONMENT'          = 'Production'
        'ConnectionStrings__WidgetWorks'  = "@Microsoft.KeyVault(SecretUri=$VaultUri/secrets/ConnectionStrings--WidgetWorks/)"
        'Jwt__SigningKey'                 = "@Microsoft.KeyVault(SecretUri=$VaultUri/secrets/Jwt--SigningKey/)"
        'Jwt__Issuer'                     = "https://$AppName.azurewebsites.net"
        'Jwt__Audience'                   = 'widgetworks-spa'
        'Payments__Provider'              = 'Mock'
        'Email__Provider'                 = 'Dev'
    }
    Write-Ok 'Set (secrets are Key Vault references, not values)'

    # ------------------------------------------------ 7. Static Web App ------
    # Created here, with the rest of the infrastructure, rather than beside the SPA upload:
    # the site is a resource, publishing to it is a deployment, and -SkipDeploy should still
    # leave you with a complete environment.
    Write-Step "Static Web App '$SwaName'"
    $null = & az staticwebapp show --name $SwaName --resource-group $ResourceGroup --output none 2>&1
    if ($LASTEXITCODE -ne 0) {
        Invoke-Az staticwebapp create --name $SwaName --resource-group $ResourceGroup `
            --location $SwaLocation --sku Free --output none | Out-Null
    } else { Write-Host '  (already exists)' }
    Write-Ok 'Ready'
}

$ApiHost = (Invoke-Az webapp show --name $AppName --resource-group $ResourceGroup --query defaultHostName -o tsv)
$ApiUrl  = "https://$ApiHost"

if ($SkipDeploy) { Write-Ok "Infra only. API: $ApiUrl"; Pop-Location; exit 0 }

# The publish is framework-dependent, so the web app has to supply the .NET version the app targets.
# Checked here because nothing has been replaced yet: the version already running stays up.
Write-Step "Checking the .NET version $AppName runs"
$LinuxFx = "$(Invoke-Az webapp config show --name $AppName --resource-group $ResourceGroup --query linuxFxVersion -o tsv)".Trim()
$WebAppVersion = Get-WebAppVersion $LinuxFx
if ($WebAppVersion -ne $AppVersion) {
    # On Windows az is a batch file, which reads a bare | as a pipe, hence both sets of quotes.
    $fx = $Runtime.Replace(':', '|')
    if ($IsWindows) { $fx = "`"$fx`"" }
    Write-Warn "The app targets .NET $AppVersion ($TargetFramework) but the web app runs .NET $WebAppVersion ($LinuxFx). The app would not start."
    Write-Host '      Nothing was deployed. Change the web app, then run this again at once with -SkipInfra, because the' -ForegroundColor Yellow
    Write-Host '      version running now may not start on the new runtime:' -ForegroundColor Yellow
    Write-Host "        az webapp config set --name $AppName --resource-group $ResourceGroup --linux-fx-version '$fx'" -ForegroundColor Yellow
    Stop-With 'The .NET versions differ.'
}
Write-Ok "$TargetFramework on $LinuxFx"

# ------------------------------------------------- 7. publish + audit API ----
# Names this one deployment, so that /health can say which build is answering. The time and a random
# part are in it because the same commit, or uncommitted changes, can be deployed twice.
$Commit = 'unknown'
if (Get-Command git -ErrorAction SilentlyContinue) {
    $described = & git describe --always --dirty --abbrev=12 '--exclude=*' 2>$null
    if ($LASTEXITCODE -eq 0) { $Commit = $described }
}
$BuildId = "$Commit.manual.$((Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')).$([guid]::NewGuid().ToString('N').Substring(0, 8))"

Write-Step "Publishing the API (Release) as build $BuildId"
$Stage = Join-Path ([System.IO.Path]::GetTempPath()) "ww-publish-$([guid]::NewGuid())"
$Zip   = Join-Path ([System.IO.Path]::GetTempPath()) "ww-api-$([guid]::NewGuid()).zip"
try {
    & dotnet publish $ApiProject -c Release -o $Stage "-p:SourceRevisionId=$BuildId" --nologo -v q
    if ($LASTEXITCODE -ne 0) { Stop-With 'dotnet publish failed.' }
    Write-Ok 'Published to a scratch directory outside the repo'

    # The guard. Anything here that is not build output means the repo is about to be served.
    Write-Step 'Auditing the publish output'
    $bad = @()
    $bad += Get-ChildItem $Stage -Recurse -File -Include '*.cs','*.csproj','*.sln','*.slnx','.env','.env.*','docker-compose*.yml' -ErrorAction SilentlyContinue
    foreach ($d in '.git', 'node_modules', 'src', 'web', 'tests', 'docs') {
        $p = Join-Path $Stage $d
        if (Test-Path $p) { $bad += Get-Item $p }
    }
    if ($bad.Count -gt 0) {
        $bad | ForEach-Object { Write-Host "  X   $($_.Name)" -ForegroundColor Red }
        Stop-With 'Publish output contains files that must never be deployed. Aborting.'
    }

    foreach ($required in 'WidgetWorks.WebApi.dll', 'appsettings.json') {
        if (-not (Test-Path (Join-Path $Stage $required))) { Stop-With "$required missing - publish produced no runnable app." }
    }
    # Without its name in the dll, the new build could never be recognised after the deploy.
    $dll = [System.IO.File]::ReadAllBytes((Join-Path $Stage 'WidgetWorks.WebApi.dll'))
    if (-not [System.Text.Encoding]::ASCII.GetString($dll).Contains($BuildId)) {
        Stop-With "WidgetWorks.WebApi.dll does not carry build id $BuildId."
    }
    $fileCount = (Get-ChildItem $Stage -Recurse -File).Count
    Write-Ok "Build output only ($fileCount files); app dll and appsettings.json present"

    # Zip the CONTENTS. Zipping the folder nests everything a level down and serves nothing.
    Compress-Archive -Path (Join-Path $Stage '*') -DestinationPath $Zip -Force
    Write-Step "Deploying to $AppName"
    # az would also wait for the app to start, and end this script here if it did not, leaving a bad
    # app running. Section 8 makes that decision, so az only reports that the files are in place.
    Invoke-Az webapp deploy --name $AppName --resource-group $ResourceGroup --type zip --src-path $Zip `
        --track-status false --output none | Out-Null
    Write-Ok 'Deployed'
}
finally {
    if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
    if (Test-Path $Zip)   { Remove-Item $Zip -Force }
}

# ------------------------------------------------------------ 8. health ------
# The quota guard. An app that keeps failing chews through the F1 daily allowance, and a stopped one
# costs nothing. So the app is stopped unless the new build is healthy, or an earlier one still is.
#
# An earlier run may have left the app stopped, and a stopped app answers 403 for ever, so start it
# first. A failed start is only reported, because the health check decides.
Write-Step "Starting $AppName and waiting for the new build on $ApiUrl/health"
$out = & az webapp start --name $AppName --resource-group $ResourceGroup --output none 2>&1
if ($LASTEXITCODE -ne 0) { Write-Warn "Azure did not accept the request to start the app; checking its health anyway.`n$out" }

$LogHint = "The log stays empty until logging is turned on: see 'Turning the application log on' in docs/handbook/09-runbook.md."
$health = Wait-ForBuild -Url "$ApiUrl/health" -BuildId $BuildId
if ($health -eq 'EarlierBuild') {
    Write-Warn 'An earlier build is still answering and is healthy, so the app is left running.'
    Write-Host '      The new files are already in place, so a restart could start the new build. See why it is not up:' -ForegroundColor Yellow
    Write-Host "        az webapp log tail --name $AppName --resource-group $ResourceGroup" -ForegroundColor Yellow
    Write-Host "      $LogHint" -ForegroundColor Yellow
    Stop-With 'The new build did not answer in time.'
}
if ($health -ne 'Healthy') {
    # Said before the stop, so that a failed stop cannot hide it.
    $reason = if ($health -eq 'Unhealthy') { 'The new build started but could not prepare its database.' }
              else { 'Nothing healthy answered in time. Either the app could not start, or it could not reach its database.' }
    Write-Warn $reason
    Write-Host '      Fix it (for the database, start with ConnectionStrings--WidgetWorks in the vault), then run this' -ForegroundColor Yellow
    Write-Host '      again with -SkipInfra, which also starts the app. Or start it yourself and watch the log:' -ForegroundColor Yellow
    Write-Host "        az webapp start --name $AppName --resource-group $ResourceGroup" -ForegroundColor Yellow
    Write-Host "        az webapp log tail --name $AppName --resource-group $ResourceGroup" -ForegroundColor Yellow
    Write-Host "      $LogHint" -ForegroundColor Yellow
    Write-Warn 'Stopping the app so it cannot consume CPU quota while you investigate.'
    Invoke-Az webapp stop --name $AppName --resource-group $ResourceGroup --output none | Out-Null
    Stop-With 'The files were deployed but the new build is not healthy. The app is stopped.'
}
Write-Ok "Healthy: build $BuildId is answering"

# ----------------------------------------------------------- 9. SPA + SWA ----
# Vite inlines these at BUILD time, so the API must already exist. Both are public values.
Write-Step 'Building the SPA (production)'
$env:VITE_API_BASE_URL    = $ApiUrl
$env:VITE_GOOGLE_CLIENT_ID = $GoogleClientId
# The versions in package-lock.json, not whatever node_modules happens to hold.
& npm --prefix web ci --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { Stop-With 'npm ci failed.' }
& npm --prefix web run build
if ($LASTEXITCODE -ne 0) { Stop-With 'SPA build failed.' }

# staticwebapp.config.json ships with a placeholder because the API hostname is unknown until now.
# Without this substitution the CSP blocks every call the SPA makes to its own API.
$cfg = 'web/dist/staticwebapp.config.json'
if (-not (Test-Path $cfg)) { Stop-With "$cfg missing - it must live in web/public/ so Vite emits it." }
(Get-Content $cfg -Raw).Replace('https://REPLACE_API_ORIGIN', $ApiUrl) | Set-Content $cfg -NoNewline
if ((Get-Content $cfg -Raw) -match 'REPLACE_API_ORIGIN') { Stop-With 'CSP placeholder not substituted.' }
Write-Ok 'Built; CSP now allows the API origin and accounts.google.com'

$SwaToken = (Invoke-Az staticwebapp secrets list --name $SwaName --resource-group $ResourceGroup `
    --query properties.apiKey -o tsv)
Publish-Site -Folder './web/dist' -Token $SwaToken
if ($LASTEXITCODE -ne 0) { Stop-With 'SPA deploy failed.' }

$SwaHost = (Invoke-Az staticwebapp show --name $SwaName --resource-group $ResourceGroup --query defaultHostname -o tsv)
$SwaUrl  = "https://$SwaHost"
Write-Ok "SPA deployed to $SwaUrl"

# ---------------------------------------------------------- 10. CORS loop ----
# Named origin, never a wildcard - the app sends credentials. App__BaseUrl is what password-reset
# emails build their links from; left at localhost it sends customers to their own machine.
#
# RateLimiting__TrustForwardedFor rides along here, in the block that runs on every provision,
# rather than in section 6 which -SkipInfra skips. It is a correctness setting, not an
# infrastructure one: App Service is a reverse proxy, so every request reaches the app carrying
# the proxy's address. Left false, all callers collapse into one throttling partition and the
# per-caller limits become a global cap that the first busy minute trips for everybody. The app
# logs a warning when the setting and the traffic disagree, but a provision run should not
# produce an environment that needs the warning.
#
# RateLimiting__TrustedProxyHops is deliberately NOT set here: it ships as 1 in appsettings.json,
# which is right for App Service on its own. It decides which entry of X-Forwarded-For is believed,
# and since a proxy appends rather than replaces, everything left of that entry is caller-supplied.
# Put a CDN or WAF in front of this app and it must be raised to 2 - otherwise the value read is one
# hop nearer the caller than it should be.
Write-Step 'Wiring CORS, email links, and proxy-aware throttling'
Set-AppSettings -App $AppName -Group $ResourceGroup -Settings @{
    'Cors__AllowedOrigins'                = $SwaUrl
    'App__BaseUrl'                        = $SwaUrl
    'RateLimiting__TrustForwardedFor'     = 'true'
}
Write-Ok 'Set'

# ------------------------------------------------------- 11. health probe ----
# /health is liveness and deliberately does not touch the database - the keep-warm schedule pings
# it every few minutes, and waking a serverless database on that cadence would cost far more than
# the free allowance. /health/ready is the one that answers "can this instance actually serve",
# so that is what the platform should watch.
#
# Health check needs Basic or higher; on the F1 free tier the setting does not apply. Rather than
# fail a free-tier provision, say so and point at the substitute.
Write-Step 'Health check path'
if ($Sku -eq 'F1' -or $Sku -eq 'D1') {
    Write-Warn "Health check is not available on the $Sku tier - skipping."
    Write-Host '      Substitute: point an external monitor (or a scheduled workflow) at' -ForegroundColor DarkGray
    Write-Host "      $ApiUrl/health/ready on a 30-60 minute interval. Not more often:" -ForegroundColor DarkGray
    Write-Host '      a readiness check wakes the database, which is what /health avoids.' -ForegroundColor DarkGray
} else {
    Invoke-Az webapp config set --name $AppName --resource-group $ResourceGroup `
        --health-check-path '/health/ready' --output none | Out-Null
    Write-Ok 'Probing /health/ready (readiness, queries the database)'
}

Write-Host @"

Done
------------------------------------------------------------
  API   : $ApiUrl
  SPA   : $SwaUrl
  Vault : $VaultName
  Group : $ResourceGroup

  Teardown : az group delete --name $ResourceGroup --yes --no-wait
  Stop API : az webapp stop --name $AppName --resource-group $ResourceGroup
------------------------------------------------------------
"@ -ForegroundColor Green

Pop-Location
