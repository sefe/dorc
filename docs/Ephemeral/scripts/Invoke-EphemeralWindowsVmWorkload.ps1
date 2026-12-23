<#
.SYNOPSIS
    Idempotent ephemeral lifecycle script for on-premises Windows VM workloads.

.DESCRIPTION
    Provisions or tears down an isolated IIS App Pool, IIS Website, application
    directory (C:\Ephemeral\<slug>), and optional Windows Service on a dedicated
    ephemeral Windows host. Refuses to target any host listed in
    DOrcInheritedSharedHostNames.
#>
[CmdletBinding()]
param(
    [Parameter()]
    [string]$DOrcIsEphemeral = $env:DOrcIsEphemeral,

    [Parameter()]
    [ValidateSet('provision', 'destroy')]
    [string]$DOrcEphemeralOperation = $(if ($env:DOrcEphemeralOperation) { $env:DOrcEphemeralOperation } else { 'provision' }),

    [Parameter()]
    [string]$DOrcEphemeralEnvironmentName = $env:DOrcEphemeralEnvironmentName,

    [Parameter()]
    [string]$DOrcEphemeralEnvironmentSlug = $env:DOrcEphemeralEnvironmentSlug,

    [Parameter()]
    [string]$DOrcEphemeralEnvironmentTier = $env:DOrcEphemeralEnvironmentTier,

    [Parameter()]
    [string]$DOrcEphemeralBaseEnvironmentName = $env:DOrcEphemeralBaseEnvironmentName,

    [Parameter()]
    [string]$DOrcEphemeralExpiresAtUtc = $env:DOrcEphemeralExpiresAtUtc,

    [Parameter()]
    [string]$DOrcInheritedSharedHostNames = $env:DOrcInheritedSharedHostNames,

    [Parameter(Mandatory)]
    [string]$TargetHostName,

    [Parameter()]
    [string]$RootDirectory = 'C:\Ephemeral',

    [Parameter()]
    [string]$AppPackagePath = '',

    [Parameter()]
    [int]$SitePort = 8080,

    [Parameter()]
    [string]$HostHeader = '',

    [Parameter()]
    [string]$ServiceBinaryPath = '',

    [Parameter()]
    [switch]$UseLocalExecution
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# 1. Security & Blast-Radius Guards
# ---------------------------------------------------------------------------
if ($DOrcIsEphemeral -ine 'true') {
    throw "Refusing to run: DOrcIsEphemeral must be 'true' (received '$DOrcIsEphemeral')."
}

if ([string]::IsNullOrWhiteSpace($DOrcEphemeralEnvironmentSlug) -or
    $DOrcEphemeralEnvironmentSlug -cnotmatch '^[a-z0-9][a-z0-9-]{1,48}$') {
    throw "Invalid DOrcEphemeralEnvironmentSlug '$DOrcEphemeralEnvironmentSlug'. Expected ^[a-z0-9][a-z0-9-]{1,48}$."
}

$normalizedTarget = $TargetHostName.Trim()
if ([string]::IsNullOrWhiteSpace($normalizedTarget)) {
    throw 'TargetHostName must not be empty.'
}

$targetShortName = $normalizedTarget.Split('.')[0]
$sharedHosts = @()
if (-not [string]::IsNullOrWhiteSpace($DOrcInheritedSharedHostNames)) {
    $sharedHosts = $DOrcInheritedSharedHostNames -split '[,;]' |
        ForEach-Object { $_.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
}

foreach ($sharedHost in $sharedHosts) {
    $sharedShortName = $sharedHost.Split('.')[0]
    if ($normalizedTarget -ieq $sharedHost -or $targetShortName -ieq $sharedShortName) {
        throw "Refusing to mutate shared host '$TargetHostName': listed in DOrcInheritedSharedHostNames ('$DOrcInheritedSharedHostNames')."
    }
}

$siteName = "ephemeral-$DOrcEphemeralEnvironmentSlug"
$appPoolName = "ephemeral-$DOrcEphemeralEnvironmentSlug"
$serviceName = "DOrcEphemeral-$DOrcEphemeralEnvironmentSlug"

# ---------------------------------------------------------------------------
# 2. Remote / Local Workload ScriptBlock
# ---------------------------------------------------------------------------
$workloadScript = {
    param(
        [string]$Operation,
        [string]$Slug,
        [string]$RootDir,
        [string]$SiteName,
        [string]$AppPoolName,
        [string]$ServiceName,
        [int]$Port,
        [string]$HostHeaderValue,
        [string]$PackagePath,
        [string]$SvcBinaryPath
    )

    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'

    $fullRoot = [System.IO.Path]::GetFullPath($RootDir).TrimEnd('\', '/')
    $fullRootWithSep = $fullRoot + [System.IO.Path]::DirectorySeparatorChar
    $appRoot = [System.IO.Path]::GetFullPath((Join-Path $fullRoot $Slug))

    if (-not $appRoot.StartsWith($fullRootWithSep, [System.StringComparison]::OrdinalIgnoreCase) -or
        $appRoot -ieq $fullRoot) {
        throw "Path traversal guard triggered: '$appRoot' is not strictly inside '$fullRoot'."
    }

    Import-Module WebAdministration -ErrorAction Stop

    if ($Operation -eq 'provision') {
        if (-not (Test-Path -LiteralPath $appRoot -PathType Container)) {
            [void](New-Item -Path $appRoot -ItemType Directory -Force)
        }

        if (-not [string]::IsNullOrWhiteSpace($PackagePath)) {
            if (-not (Test-Path -LiteralPath $PackagePath)) {
                throw "AppPackagePath '$PackagePath' was not found on host '$env:COMPUTERNAME'."
            }
            Copy-Item -Path (Join-Path $PackagePath '*') -Destination $appRoot -Recurse -Force
        }

        if (-not (Test-Path -LiteralPath "IIS:\AppPools\$AppPoolName")) {
            [void](New-WebAppPool -Name $AppPoolName)
        }
        if ((Get-WebAppPoolState -Name $AppPoolName).Value -ne 'Started') {
            Start-WebAppPool -Name $AppPoolName
        }

        if (-not (Test-Path -LiteralPath "IIS:\Sites\$SiteName")) {
            $siteParams = @{
                Name            = $SiteName
                PhysicalPath    = $appRoot
                ApplicationPool = $AppPoolName
                Port            = $Port
            }
            if (-not [string]::IsNullOrWhiteSpace($HostHeaderValue)) {
                $siteParams['HostHeader'] = $HostHeaderValue
            }
            [void](New-Website @siteParams)
        }
        else {
            Set-ItemProperty -LiteralPath "IIS:\Sites\$SiteName" -Name physicalPath -Value $appRoot
            Set-ItemProperty -LiteralPath "IIS:\Sites\$SiteName" -Name applicationPool -Value $AppPoolName
        }

        if ((Get-WebsiteState -Name $SiteName).Value -ne 'Started') {
            Start-Website -Name $SiteName
        }

        if (-not [string]::IsNullOrWhiteSpace($SvcBinaryPath)) {
            $resolvedBin = if ([System.IO.Path]::IsPathRooted($SvcBinaryPath)) {
                $SvcBinaryPath
            } else {
                Join-Path $appRoot $SvcBinaryPath
            }

            $existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            if (-not $existingSvc) {
                [void](New-Service -Name $ServiceName -BinaryPathName $resolvedBin -DisplayName $ServiceName -StartupType Manual)
            }
            $svc = Get-Service -Name $ServiceName
            if ($svc.Status -ne 'Running') {
                Start-Service -Name $ServiceName
            }
        }

        Write-Output "[DOrc Ephemeral VM] Provisioned site '$SiteName' (pool '$AppPoolName') at '$appRoot' on '$env:COMPUTERNAME'."
    }
    elseif ($Operation -eq 'destroy') {
        $existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($existingSvc) {
            if ($existingSvc.Status -ne 'Stopped') {
                Stop-Service -Name $ServiceName -Force -ErrorAction Stop
            }
            & sc.exe delete $ServiceName | Out-Null
            Write-Output "[DOrc Ephemeral VM] Removed Windows Service '$ServiceName'."
        }

        if (Test-Path -LiteralPath "IIS:\Sites\$SiteName") {
            if ((Get-WebsiteState -Name $SiteName).Value -ne 'Stopped') {
                Stop-Website -Name $SiteName
            }
            Remove-Website -Name $SiteName
            Write-Output "[DOrc Ephemeral VM] Removed IIS Website '$SiteName'."
        }

        if (Test-Path -LiteralPath "IIS:\AppPools\$AppPoolName") {
            if ((Get-WebAppPoolState -Name $AppPoolName).Value -ne 'Stopped') {
                Stop-WebAppPool -Name $AppPoolName
            }
            Remove-WebAppPool -Name $AppPoolName
            Write-Output "[DOrc Ephemeral VM] Removed IIS App Pool '$AppPoolName'."
        }

        if (Test-Path -LiteralPath $appRoot -PathType Container) {
            Remove-Item -LiteralPath $appRoot -Recurse -Force
            Write-Output "[DOrc Ephemeral VM] Removed directory '$appRoot'."
        }

        Write-Output "[DOrc Ephemeral VM] Destroy completed for '$Slug' on '$env:COMPUTERNAME'."
    }
}

# ---------------------------------------------------------------------------
# 3. Execute Locally or via WinRM Invoke-Command
# ---------------------------------------------------------------------------
Write-Output "[DOrc Ephemeral VM] Operation='$DOrcEphemeralOperation' Env='$DOrcEphemeralEnvironmentName' Tier='$DOrcEphemeralEnvironmentTier' Host='$normalizedTarget' Slug='$DOrcEphemeralEnvironmentSlug'"

$argList = @(
    $DOrcEphemeralOperation.ToLowerInvariant(),
    $DOrcEphemeralEnvironmentSlug,
    $RootDirectory,
    $siteName,
    $appPoolName,
    $serviceName,
    $SitePort,
    $HostHeader,
    $AppPackagePath,
    $ServiceBinaryPath
)

$isLocal = $UseLocalExecution -or
    $normalizedTarget -ieq 'localhost' -or
    $normalizedTarget -eq '127.0.0.1' -or
    $normalizedTarget -ieq $env:COMPUTERNAME

if ($isLocal) {
    & $workloadScript @argList
}
else {
    Invoke-Command -ComputerName $normalizedTarget -ScriptBlock $workloadScript -ArgumentList $argList -ErrorAction Stop
}
