# The parts of Provision.ps1 that Test-Provision.ps1 can run by themselves, without Azure.
# The version and health checks follow the same rules as scripts/check-runtime-match.sh and
# scripts/wait-for-build.sh, which cannot be used here: `bash` on Windows may be WSL, or missing.
# Change a rule in both places.

# True when Npgsql will check that the database server is the one named in the connection string.
# Only VerifyFull does. Require encrypts but accepts any certificate, even without
# Trust Server Certificate=true, and VerifyCA accepts a valid certificate for another host.
function Test-VerifiesServer {
    param([string] $ConnectionString)
    $settings = [System.Data.Common.DbConnectionStringBuilder]::new()
    # A postgresql:// URL, or anything else that is not key=value pairs. Npgsql cannot read it either.
    # The error is dropped because the caller must not repeat any part of the string.
    try { $settings.set_ConnectionString($ConnectionString) } catch [System.ArgumentException] { return $false }
    foreach ($key in 'SSL Mode', 'SslMode') {
        if ($settings.ContainsKey($key)) { return $settings[$key] -eq 'VerifyFull' }
    }
    return $false
}

# Uploads the built site. The version is exact because npx would otherwise run whatever was published
# last, on a computer signed in to Azure. The token goes in the environment because any program on the
# computer can read a command line. The caller checks $LASTEXITCODE.
function Publish-Site {
    param([string] $Folder, [string] $Token)
    $env:SWA_CLI_DEPLOYMENT_TOKEN = $Token
    try { & npx --yes '@azure/static-web-apps-cli@2.1.0' deploy $Folder --env production }
    finally { Remove-Item Env:SWA_CLI_DEPLOYMENT_TOKEN }
}

# '11.0' from 'net11.0'. Throws on anything it cannot read, so nothing passes by accident.
function Get-FrameworkVersion {
    param([string] $TargetFramework)
    if ($TargetFramework -cnotmatch '\Anet([0-9]+\.[0-9]+)\z') {
        throw "Cannot read a .NET version from the app's target framework '$TargetFramework' (expected something like net11.0)."
    }
    return $Matches[1]
}

# '11.0' from 'dotnet|11'. Azure has used two spellings: 'DOTNETCORE|10.0' up to .NET 10, and
# 'dotnet|11' from .NET 11.
function Get-WebAppVersion {
    param([string] $LinuxFxVersion)
    if ($LinuxFxVersion -cnotmatch '\A(?:DOTNETCORE|dotnet)\|([0-9]+)(\.[0-9]+)?\z') {
        throw "Cannot read a .NET version from the web app's linuxFxVersion '$LinuxFxVersion' (expected something like dotnet|11 or DOTNETCORE|10.0)."
    }
    return $Matches[1] + ($Matches[2] ?? '.0')
}

# Waits until a health URL is answered by one particular build, and returns one of:
#   Healthy       the new build is healthy
#   Unhealthy     the new build says it is not
#   NoAnswer      nothing healthy answered in time
#   EarlierBuild  an earlier build is still answering, and it is healthy
#
# After a deploy, Azure lets the old process answer until the new one is up, so a 200 only counts
# when it names the new build. The body is never printed: it comes from outside.
function Wait-ForBuild {
    param([string] $Url, [string] $BuildId, [int] $WaitSeconds = 360, [int] $PollSeconds = 6)

    # UTC, so that a clock change in the middle cannot move the deadline by an hour.
    $deadline         = (Get-Date).ToUniversalTime().AddSeconds($WaitSeconds)
    $seenEarlierBuild = $false
    $extraTries       = 3
    while ($true) {
        $code = 0
        $body = ''
        try {
            $response = Invoke-WebRequest $Url -TimeoutSec 20 -SkipHttpErrorCheck
            $code = [int] $response.StatusCode
            $body = [string] $response.Content
        }
        catch [System.Net.Http.HttpRequestException], [System.OperationCanceledException], [System.IO.IOException] {
            # Refused, timed out or cut off. That is normal while the app starts, so it is one more
            # "not yet". Any other exception is a fault in this script and must not look like one.
            $code = 0
        }

        # Only the app itself can name its build. Azure's own 503 page cannot.
        if ($body.Contains("`"build`":`"$BuildId`"")) {
            if ($code -eq 200) { return 'Healthy' }
            if ($code -eq 503) { return 'Unhealthy' }
        }

        if ($code -eq 200) {
            Write-Host '  ... 200, but not from the new build yet'
            $seenEarlierBuild = $true
        }
        else { Write-Host "  ... $(if ($code) { $code } else { 'no response' })" }

        if ((Get-Date).ToUniversalTime() -ge $deadline) {
            if ($code -eq 200) { return 'EarlierBuild' }
            # The last answer decides whether the caller stops the app. If an earlier build was
            # well, one lost answer must not take the site down, so ask a few more times first.
            if (-not $seenEarlierBuild -or $extraTries -eq 0) { return 'NoAnswer' }
            $extraTries--
        }
        Start-Sleep -Seconds $PollSeconds
    }
}
