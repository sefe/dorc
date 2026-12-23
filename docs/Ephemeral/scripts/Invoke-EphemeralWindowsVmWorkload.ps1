<#
.SYNOPSIS
    Idempotent ephemeral lifecycle script for on-premises Windows VM workloads.

.DESCRIPTION
    Provisions or tears down an isolated IIS App Pool, IIS Website, application
    directory (C:\EphemeralApps\<slug>), and optional Windows Service on a dedicated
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
    [string]$RootDirectory = 'C:\EphemeralApps',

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
    $DOrcEphemeralEnvironmentSlug -cnotmatch '^[a-z0-9][a-z0-9-]{0,47}$') {
    throw "Invalid DOrcEphemeralEnvironmentSlug '$DOrcEphemeralEnvironmentSlug'. Expected ^[a-z0-9][a-z0-9-]{0,47}$."
}

$normalizedTarget = $TargetHostName.Trim()
if ([string]::IsNullOrWhiteSpace($normalizedTarget)) {
    throw 'TargetHostName must not be empty.'
}

function Get-CanonicalVmHostIdentifiers {
    param(
        [Parameter(Mandatory)][string]$RawHost,
        [Parameter()][bool]$IncludeLocalHost = $false
    )

    $candidate = $RawHost.Trim().Trim('[', ']')
    $identifiers = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)

    if (-not [string]::IsNullOrWhiteSpace($candidate)) {
        [void]$identifiers.Add($candidate)
        if ($candidate -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -and $candidate -notmatch ':') {
            $short = $candidate.Split('.')[0]
            if (-not [string]::IsNullOrWhiteSpace($short)) {
                [void]$identifiers.Add($short)
            }
        }
    }

    $loopbackValues = @('localhost', '127.0.0.1', '::1', '.')
    if ($IncludeLocalHost -or ($loopbackValues -contains $candidate.ToLowerInvariant())) {
        if (-not [string]::IsNullOrWhiteSpace($env:COMPUTERNAME)) {
            [void]$identifiers.Add($env:COMPUTERNAME.Trim())
        }
        try {
            $dnsHost = [System.Net.Dns]::GetHostEntry('').HostName
            if (-not [string]::IsNullOrWhiteSpace($dnsHost)) {
                [void]$identifiers.Add($dnsHost.Trim())
                [void]$identifiers.Add($dnsHost.Trim().Split('.')[0])
            }
        }
        catch {
            # Best-effort FQDN resolution
        }
    }

    return ,$identifiers
}

function Assert-SafeRootDirectory {
    param([Parameter(Mandatory)][string]$CandidateRoot)

    if ([string]::IsNullOrWhiteSpace($CandidateRoot)) {
        throw 'RootDirectory must not be empty.'
    }
    if ($CandidateRoot -match '^\s*(\\\\|//)') {
        throw "Invalid RootDirectory '$CandidateRoot': UNC paths are forbidden."
    }
    if ($CandidateRoot.Trim() -notmatch '^[A-Za-z]:\\') {
        throw "Invalid RootDirectory '$CandidateRoot': must be an absolute local drive path (for example 'C:\EphemeralApps')."
    }

    $normalized = [System.IO.Path]::GetFullPath($CandidateRoot.Trim()).TrimEnd('\', '/')
    $driveRoot = [System.IO.Path]::GetPathRoot($normalized).TrimEnd('\', '/')
    if ([string]::IsNullOrWhiteSpace($driveRoot) -or $normalized -ieq $driveRoot) {
        throw "Invalid RootDirectory '$CandidateRoot': drive roots are forbidden."
    }

    $blockedPrefixes = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($env:SystemRoot)) {
        $blockedPrefixes.Add([System.IO.Path]::GetFullPath($env:SystemRoot).TrimEnd('\', '/'))
    }
    foreach ($sysFolder in @('Windows', 'Program Files', 'Program Files (x86)', 'Users', 'ProgramData')) {
        $blockedPrefixes.Add("$driveRoot\$sysFolder")
    }

    foreach ($blocked in $blockedPrefixes) {
        if ($normalized -ieq $blocked -or
            $normalized.StartsWith("$blocked\", [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Invalid RootDirectory '$CandidateRoot': system directory '$blocked' is forbidden."
        }
    }

    $relativeToDrive = $normalized.Substring($driveRoot.Length).TrimStart('\', '/')
    $topLevelDir = ($relativeToDrive -split '[\\/]')[0]
    $allowedTopLevelDirs = @('EphemeralApps', 'Ephemeral')
    if ($allowedTopLevelDirs -notcontains $topLevelDir) {
        throw "Invalid RootDirectory '$CandidateRoot': top-level directory '$topLevelDir' must be under an allowlisted ephemeral base ($($allowedTopLevelDirs -join ', '))."
    }
}

Assert-SafeRootDirectory -CandidateRoot $RootDirectory

$targetHostIds = Get-CanonicalVmHostIdentifiers -RawHost $normalizedTarget -IncludeLocalHost ([bool]$UseLocalExecution)
$sharedHosts = @()
if (-not [string]::IsNullOrWhiteSpace($DOrcInheritedSharedHostNames)) {
    $sharedHosts = $DOrcInheritedSharedHostNames -split '[,;]' |
        ForEach-Object { $_.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
}

foreach ($sharedHost in $sharedHosts) {
    $sharedHostIds = Get-CanonicalVmHostIdentifiers -RawHost $sharedHost
    if ($targetHostIds.Overlaps($sharedHostIds)) {
        throw "Refusing to mutate shared host '$TargetHostName' (UseLocalExecution=$UseLocalExecution): matches inherited shared host '$sharedHost' in DOrcInheritedSharedHostNames ('$DOrcInheritedSharedHostNames')."
    }
}

$effectiveHostHeader = if (-not [string]::IsNullOrWhiteSpace($HostHeader)) {
    $HostHeader.Trim()
}
else {
    "$DOrcEphemeralEnvironmentSlug.ephemeral.local"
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

    function Assert-SafeRootDirectory {
        param([Parameter(Mandatory)][string]$CandidateRoot)

        if ([string]::IsNullOrWhiteSpace($CandidateRoot)) {
            throw 'RootDirectory must not be empty.'
        }
        if ($CandidateRoot -match '^\s*(\\\\|//)') {
            throw "Invalid RootDirectory '$CandidateRoot': UNC paths are forbidden."
        }
        if ($CandidateRoot.Trim() -notmatch '^[A-Za-z]:\\') {
            throw "Invalid RootDirectory '$CandidateRoot': must be an absolute local drive path (for example 'C:\EphemeralApps')."
        }

        $normalized = [System.IO.Path]::GetFullPath($CandidateRoot.Trim()).TrimEnd('\', '/')
        $driveRoot = [System.IO.Path]::GetPathRoot($normalized).TrimEnd('\', '/')
        if ([string]::IsNullOrWhiteSpace($driveRoot) -or $normalized -ieq $driveRoot) {
            throw "Invalid RootDirectory '$CandidateRoot': drive roots are forbidden."
        }

        $blockedPrefixes = New-Object System.Collections.Generic.List[string]
        if (-not [string]::IsNullOrWhiteSpace($env:SystemRoot)) {
            $blockedPrefixes.Add([System.IO.Path]::GetFullPath($env:SystemRoot).TrimEnd('\', '/'))
        }
        foreach ($sysFolder in @('Windows', 'Program Files', 'Program Files (x86)', 'Users', 'ProgramData')) {
            $blockedPrefixes.Add("$driveRoot\$sysFolder")
        }

        foreach ($blocked in $blockedPrefixes) {
            if ($normalized -ieq $blocked -or
                $normalized.StartsWith("$blocked\", [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Invalid RootDirectory '$CandidateRoot': system directory '$blocked' is forbidden."
            }
        }

        $relativeToDrive = $normalized.Substring($driveRoot.Length).TrimStart('\', '/')
        $topLevelDir = ($relativeToDrive -split '[\\/]')[0]
        $allowedTopLevelDirs = @('EphemeralApps', 'Ephemeral')
        if ($allowedTopLevelDirs -notcontains $topLevelDir) {
            throw "Invalid RootDirectory '$CandidateRoot': top-level directory '$topLevelDir' must be under an allowlisted ephemeral base ($($allowedTopLevelDirs -join ', '))."
        }
    }

    function Assert-NotReparsePoint {
        param([Parameter(Mandatory)][string]$PathToCheck)

        if (Test-Path -LiteralPath $PathToCheck) {
            $attrs = [System.IO.File]::GetAttributes($PathToCheck)
            if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Security guard triggered: '$PathToCheck' is a symlink or reparse point."
            }
        }
    }

    function Assert-NoReparsePointInPath {
        param(
            [Parameter(Mandatory)][string]$BasePath,
            [Parameter(Mandatory)][string]$TargetPath
        )

        $normBase = [System.IO.Path]::GetFullPath($BasePath).TrimEnd('\', '/')
        $normTarget = [System.IO.Path]::GetFullPath($TargetPath).TrimEnd('\', '/')
        $driveRoot = [System.IO.Path]::GetPathRoot($normBase)

        $current = $driveRoot.TrimEnd('\', '/')
        $baseRelative = $normBase.Substring($driveRoot.Length).Trim('\', '/')
        if (-not [string]::IsNullOrEmpty($baseRelative)) {
            foreach ($segment in ($baseRelative -split '[\\/]')) {
                if ([string]::IsNullOrEmpty($segment)) { continue }
                $current = "$current\$segment"
                Assert-NotReparsePoint -PathToCheck $current
            }
        }

        if ($normTarget.Length -gt $normBase.Length) {
            $rel = $normTarget.Substring($normBase.Length).Trim('\', '/')
            if (-not [string]::IsNullOrEmpty($rel)) {
                foreach ($segment in ($rel -split '[\\/]')) {
                    if ([string]::IsNullOrEmpty($segment)) { continue }
                    $current = "$current\$segment"
                    Assert-NotReparsePoint -PathToCheck $current
                }
            }
        }
    }

    Assert-SafeRootDirectory -CandidateRoot $RootDir

    $fullRoot = [System.IO.Path]::GetFullPath($RootDir).TrimEnd('\', '/')
    $fullRootWithSep = $fullRoot + [System.IO.Path]::DirectorySeparatorChar
    $appRoot = [System.IO.Path]::GetFullPath((Join-Path $fullRoot $Slug))
    $appRootWithSep = $appRoot.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar

    if (-not $appRoot.StartsWith($fullRootWithSep, [System.StringComparison]::OrdinalIgnoreCase) -or
        $appRoot -ieq $fullRoot) {
        throw "Path traversal guard triggered: '$appRoot' is not strictly inside '$fullRoot'."
    }

    Assert-NoReparsePointInPath -BasePath $fullRoot -TargetPath $appRoot

    Import-Module WebAdministration -ErrorAction Stop

    if ($Operation -eq 'provision') {
        if (-not (Test-Path -LiteralPath $appRoot -PathType Container)) {
            [void](New-Item -Path $appRoot -ItemType Directory -Force)
        }
        Assert-NoReparsePointInPath -BasePath $fullRoot -TargetPath $appRoot

        if (-not [string]::IsNullOrWhiteSpace($PackagePath)) {
            if (-not (Test-Path -LiteralPath $PackagePath -PathType Container)) {
                throw "AppPackagePath '$PackagePath' was not found on host '$env:COMPUTERNAME'."
            }
            Get-ChildItem -LiteralPath $PackagePath -Force | ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination $appRoot -Recurse -Force
            }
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
                HostHeader      = $HostHeaderValue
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
            $candidateBin = if ([System.IO.Path]::IsPathRooted($SvcBinaryPath)) {
                $SvcBinaryPath
            } else {
                Join-Path $appRoot $SvcBinaryPath
            }
            $resolvedBin = [System.IO.Path]::GetFullPath($candidateBin)

            if (-not $resolvedBin.StartsWith($appRootWithSep, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "ServiceBinaryPath '$SvcBinaryPath' resolves to '$resolvedBin', which is outside '$appRoot'."
            }
            if (-not (Test-Path -LiteralPath $resolvedBin -PathType Leaf)) {
                throw "Resolved ServiceBinaryPath '$resolvedBin' does not exist."
            }
            Assert-NoReparsePointInPath -BasePath $fullRoot -TargetPath $resolvedBin

            $quotedBinPath = "`"$resolvedBin`""
            $existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            if (-not $existingSvc) {
                [void](New-Service -Name $ServiceName -BinaryPathName $quotedBinPath -DisplayName $ServiceName -StartupType Manual)
            }
            $svc = Get-Service -Name $ServiceName
            if ($svc.Status -ne 'Running') {
                Start-Service -Name $ServiceName
            }
        }

        Write-Output "[DOrc Ephemeral VM] Provisioned site '$SiteName' (pool '$AppPoolName', hostHeader '$HostHeaderValue', port $Port) at '$appRoot' on '$env:COMPUTERNAME'."
    }
    elseif ($Operation -eq 'destroy') {
        $existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($existingSvc) {
            if ($existingSvc.Status -ne 'Stopped') {
                Stop-Service -Name $ServiceName -Force -ErrorAction Stop
            }
            $scOutput = & sc.exe delete $ServiceName 2>&1
            $scExit = $LASTEXITCODE
            if ($scExit -ne 0 -and $scExit -ne 1060) {
                throw "sc.exe delete '$ServiceName' failed with exit code ${scExit}: $($scOutput -join ' ')"
            }

            $deadline = [DateTime]::UtcNow.AddSeconds(15)
            while ([DateTime]::UtcNow -lt $deadline) {
                if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
                    break
                }
                Start-Sleep -Milliseconds 500
            }
            if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
                throw "Windows Service '$ServiceName' still exists after sc.exe delete."
            }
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
            Assert-NoReparsePointInPath -BasePath $fullRoot -TargetPath $appRoot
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
    $effectiveHostHeader,
    $AppPackagePath,
    $ServiceBinaryPath
)

$isLocal = $UseLocalExecution -or
    $normalizedTarget -ieq 'localhost' -or
    $normalizedTarget -eq '127.0.0.1' -or
    $normalizedTarget -eq '::1' -or
    $normalizedTarget -eq '.' -or
    $normalizedTarget -ieq $env:COMPUTERNAME

if ($isLocal) {
    & $workloadScript @argList
}
else {
    Invoke-Command -ComputerName $normalizedTarget -ScriptBlock $workloadScript -ArgumentList $argList -ErrorAction Stop
}
