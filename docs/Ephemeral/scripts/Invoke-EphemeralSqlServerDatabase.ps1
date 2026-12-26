<#
.SYNOPSIS
    Idempotent ephemeral lifecycle script for on-premises SQL Server databases.

.DESCRIPTION
    Provisions or destroys an isolated ephemeral SQL Server database named
    ephemeral_<slug_underscored> using DOrc's standardized ephemeral PowerShell
    contract. Uses parameterized T-SQL and QUOTENAME() to prevent SQL injection,
    and refuses system databases or the inherited base database.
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
    [string]$SqlServerInstance,

    [Parameter()]
    [string]$BaseDatabaseName = '',

    [Parameter()]
    [string]$DacpacPath = '',

    [Parameter()]
    [string]$SqlPackagePath = 'sqlpackage',

    [Parameter()]
    [string]$BackupFilePath = '',

    [Parameter()]
    [int]$CommandTimeoutSeconds = 120,

    [Parameter()]
    [switch]$TrustServerCertificate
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

$databaseName = "ephemeral_$($DOrcEphemeralEnvironmentSlug.Replace('-', '_'))"

if ($databaseName -cnotmatch '^ephemeral_[a-z0-9_]{1,48}$') {
    throw "Computed database name '$databaseName' failed safety validation."
}

$blockedSystemDatabases = @('master', 'model', 'msdb', 'tempdb')
if ($blockedSystemDatabases -contains $databaseName.ToLowerInvariant()) {
    throw "Refusing to operate on SQL Server system database '$databaseName'."
}

if (-not [string]::IsNullOrWhiteSpace($BaseDatabaseName) -and
    $databaseName -ieq $BaseDatabaseName.Trim()) {
    throw "Refusing to operate on BaseDatabaseName '$BaseDatabaseName'."
}

function Get-CanonicalSqlHostIdentifiers {
    param([Parameter(Mandatory)][string]$RawHost)

    $candidate = $RawHost.Trim()
    if ($candidate -match '^(?i)(tcp|np|lpc):(.+)$') {
        $candidate = $Matches[2].Trim()
    }
    if ($candidate -match '^([^,]+),\d+$') {
        $candidate = $Matches[1].Trim()
    }
    if ($candidate -match '^([^\\]+)\\.+$') {
        $candidate = $Matches[1].Trim()
    }
    $candidate = $candidate.Trim('[', ']')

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

    $loopbackValues = @('localhost', '.', '(local)', '127.0.0.1', '::1')
    if ($loopbackValues -contains $candidate.ToLowerInvariant()) {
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

function Assert-ValidSqlPackagePath {
    param([Parameter(Mandatory)][string]$CandidatePath)

    if ([string]::IsNullOrWhiteSpace($CandidatePath)) {
        throw 'SqlPackagePath must not be empty.'
    }
    if ($CandidatePath -match '^\s*(\\\\|//)') {
        throw "Invalid SqlPackagePath '$CandidatePath': UNC paths are forbidden."
    }
    if ($CandidatePath -match '[;&|`$<>''"\r\n\t\x00-\x1F\x7F]') {
        throw "Invalid SqlPackagePath '$CandidatePath': contains forbidden characters."
    }

    $fileName = [System.IO.Path]::GetFileName($CandidatePath)
    if ($fileName -ine 'sqlpackage' -and $fileName -ine 'sqlpackage.exe') {
        throw "Invalid SqlPackagePath '$CandidatePath': executable must be 'sqlpackage' or 'sqlpackage.exe'."
    }
}

Assert-ValidSqlPackagePath -CandidatePath $SqlPackagePath

$targetHostIds = Get-CanonicalSqlHostIdentifiers -RawHost $SqlServerInstance
$sharedHosts = @()
if (-not [string]::IsNullOrWhiteSpace($DOrcInheritedSharedHostNames)) {
    $sharedHosts = $DOrcInheritedSharedHostNames -split '[,;]' |
        ForEach-Object { $_.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
}

foreach ($sharedHost in $sharedHosts) {
    $sharedHostIds = Get-CanonicalSqlHostIdentifiers -RawHost $sharedHost
    if ($targetHostIds.Overlaps($sharedHostIds)) {
        throw "Refusing to target SQL Server instance '$SqlServerInstance': host matches inherited shared host '$sharedHost' in DOrcInheritedSharedHostNames."
    }
}

# ---------------------------------------------------------------------------
# 2. Parameterized SQL Helpers (Zero SQL Injection)
# ---------------------------------------------------------------------------
function New-MasterSqlConnection {
    param(
        [Parameter(Mandatory)][string]$ServerInstance,
        [Parameter(Mandatory)][bool]$AllowUntrustedCertificate
    )

    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = $ServerInstance
    $builder['Initial Catalog'] = 'master'
    $builder['Integrated Security'] = $true
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = $AllowUntrustedCertificate

    return New-Object System.Data.SqlClient.SqlConnection($builder.ConnectionString)
}

function Invoke-ParameterizedSqlCommand {
    param(
        [Parameter(Mandatory)][System.Data.SqlClient.SqlConnection]$Connection,
        [Parameter(Mandatory)][string]$Query,
        [Parameter(Mandatory)][hashtable]$Parameters,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )

    $command = $Connection.CreateCommand()
    try {
        $command.CommandText = $Query
        $command.CommandTimeout = $TimeoutSeconds

        foreach ($entry in $Parameters.GetEnumerator()) {
            $sqlParam = $command.Parameters.Add("@$($entry.Key)", [System.Data.SqlDbType]::NVarChar, 4000)
            $sqlParam.Value = [string]$entry.Value
        }

        [void]$command.ExecuteNonQuery()
    }
    finally {
        $command.Dispose()
    }
}

function Invoke-ParameterizedMasterQuery {
    param(
        [Parameter(Mandatory)][string]$ServerInstance,
        [Parameter(Mandatory)][string]$Query,
        [Parameter(Mandatory)][hashtable]$Parameters,
        [Parameter(Mandatory)][int]$TimeoutSeconds,
        [Parameter()][bool]$AllowUntrustedCertificate = $false
    )

    $connection = New-MasterSqlConnection -ServerInstance $ServerInstance -AllowUntrustedCertificate $AllowUntrustedCertificate
    try {
        $connection.Open()
        Invoke-ParameterizedSqlCommand `
            -Connection $connection `
            -Query $Query `
            -Parameters $Parameters `
            -TimeoutSeconds $TimeoutSeconds
    }
    finally {
        if ($connection.State -ne [System.Data.ConnectionState]::Closed) {
            $connection.Close()
        }
        $connection.Dispose()
    }
}

function Invoke-ParameterizedMasterReader {
    param(
        [Parameter(Mandatory)][string]$ServerInstance,
        [Parameter(Mandatory)][string]$Query,
        [Parameter(Mandatory)][hashtable]$Parameters,
        [Parameter(Mandatory)][int]$TimeoutSeconds,
        [Parameter()][bool]$AllowUntrustedCertificate = $false
    )

    $connection = New-MasterSqlConnection -ServerInstance $ServerInstance -AllowUntrustedCertificate $AllowUntrustedCertificate
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $Query
        $command.CommandTimeout = $TimeoutSeconds

        foreach ($entry in $Parameters.GetEnumerator()) {
            $sqlParam = $command.Parameters.Add("@$($entry.Key)", [System.Data.SqlDbType]::NVarChar, 4000)
            $sqlParam.Value = [string]$entry.Value
        }

        $rows = New-Object System.Collections.Generic.List[hashtable]
        $reader = $command.ExecuteReader()
        try {
            while ($reader.Read()) {
                $row = @{}
                for ($i = 0; $i -lt $reader.FieldCount; $i++) {
                    $colName = $reader.GetName($i)
                    $row[$colName] = if ($reader.IsDBNull($i)) { $null } else { $reader.GetValue($i) }
                }
                $rows.Add($row)
            }
        }
        finally {
            $reader.Close()
        }

        return ,$rows.ToArray()
    }
    finally {
        if ($connection.State -ne [System.Data.ConnectionState]::Closed) {
            $connection.Close()
        }
        $connection.Dispose()
    }
}

# ---------------------------------------------------------------------------
# 3. Lifecycle Operations
# ---------------------------------------------------------------------------
$allowUntrustedCert = [bool]$TrustServerCertificate
Write-Output "[DOrc Ephemeral SQL] Operation='$DOrcEphemeralOperation' Env='$DOrcEphemeralEnvironmentName' Tier='$DOrcEphemeralEnvironmentTier' Server='$SqlServerInstance' Database='$databaseName' ExpiresAtUtc='$DOrcEphemeralExpiresAtUtc'"

switch ($DOrcEphemeralOperation.ToLowerInvariant()) {
    'provision' {
        $provisionSql = @'
IF DB_ID(@dbName) IS NULL
BEGIN
    DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@dbName) + N';';
    EXEC sys.sp_executesql @sql;
END
'@
        Invoke-ParameterizedMasterQuery `
            -ServerInstance $SqlServerInstance `
            -Query $provisionSql `
            -Parameters @{ dbName = $databaseName } `
            -TimeoutSeconds $CommandTimeoutSeconds `
            -AllowUntrustedCertificate $allowUntrustedCert

        Write-Output "[DOrc Ephemeral SQL] Ensured database '$databaseName' exists on '$SqlServerInstance'."

        if (-not [string]::IsNullOrWhiteSpace($BackupFilePath)) {
            # Note: $BackupFilePath is resolved on the SQL Server host, not the DOrc runner;
            # let SQL Server validate the path via RESTORE FILELISTONLY.
            Write-Output "[DOrc Ephemeral SQL] Inspecting logical files in backup '$BackupFilePath'..."
            $defaultPathsRows = Invoke-ParameterizedMasterReader `
                -ServerInstance $SqlServerInstance `
                -Query @"
SELECT
    CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS NVARCHAR(4000)) AS DefaultDataPath,
    CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS NVARCHAR(4000)) AS DefaultLogPath
"@ `
                -Parameters @{} `
                -TimeoutSeconds $CommandTimeoutSeconds `
                -AllowUntrustedCertificate $allowUntrustedCert

            $defaultDataPath = if ($defaultPathsRows.Count -gt 0 -and $defaultPathsRows[0]['DefaultDataPath']) {
                [string]$defaultPathsRows[0]['DefaultDataPath']
            } else { '' }
            $defaultLogPath = if ($defaultPathsRows.Count -gt 0 -and $defaultPathsRows[0]['DefaultLogPath']) {
                [string]$defaultPathsRows[0]['DefaultLogPath']
            } else { '' }

            if ([string]::IsNullOrWhiteSpace($defaultDataPath) -or [string]::IsNullOrWhiteSpace($defaultLogPath)) {
                throw "Unable to resolve SQL Server InstanceDefaultDataPath / InstanceDefaultLogPath on '$SqlServerInstance'."
            }

            $defaultDataPath = $defaultDataPath.TrimEnd('\', '/')
            $defaultLogPath = $defaultLogPath.TrimEnd('\', '/')

            $fileListRows = Invoke-ParameterizedMasterReader `
                -ServerInstance $SqlServerInstance `
                -Query 'RESTORE FILELISTONLY FROM DISK = @backupFile;' `
                -Parameters @{ backupFile = $BackupFilePath } `
                -TimeoutSeconds $CommandTimeoutSeconds `
                -AllowUntrustedCertificate $allowUntrustedCert

            if ($fileListRows.Count -eq 0) {
                throw "RESTORE FILELISTONLY returned no logical files for backup '$BackupFilePath'."
            }

            $moveClauses = New-Object System.Collections.Generic.List[string]
            $paramDecls = New-Object System.Collections.Generic.List[string]
            $paramPassThrough = New-Object System.Collections.Generic.List[string]
            $restoreParams = @{
                dbName     = $databaseName
                backupFile = $BackupFilePath
            }

            $paramDecls.Add('@backupPath NVARCHAR(4000)')
            $paramPassThrough.Add('@backupPath = @backupFile')

            $dataFileIndex = 0
            $logFileIndex = 0
            for ($i = 0; $i -lt $fileListRows.Count; $i++) {
                $row = $fileListRows[$i]
                $logicalName = [string]$row['LogicalName']
                $fileType = ([string]$row['Type']).ToUpperInvariant()

                if ($fileType -eq 'S') {
                    throw "Unsupported backup '$BackupFilePath': FILESTREAM logical file '$logicalName' (Type='S') is not supported for automated ephemeral restore."
                }
                elseif ($fileType -eq 'L') {
                    $fileName = if ($logFileIndex -eq 0) { "${databaseName}_log.ldf" } else { "${databaseName}_log_${logFileIndex}.ldf" }
                    $physicalPath = $defaultLogPath.TrimEnd('\', '/') + '\' + $fileName
                    $logFileIndex++
                }
                elseif ($fileType -eq 'D') {
                    $fileName = if ($dataFileIndex -eq 0) { "${databaseName}.mdf" } else { "${databaseName}_${dataFileIndex}.ndf" }
                    $physicalPath = $defaultDataPath.TrimEnd('\', '/') + '\' + $fileName
                    $dataFileIndex++
                }
                else {
                    $origExt = [System.IO.Path]::GetExtension([string]$row['PhysicalName'])
                    if ([string]::IsNullOrWhiteSpace($origExt)) { $origExt = '.dat' }
                    $fileName = "${databaseName}_file_${i}${origExt}"
                    $physicalPath = $defaultDataPath.TrimEnd('\', '/') + '\' + $fileName
                }

                $logicalParam = "LogicalName_$i"
                $physicalParam = "PhysicalPath_$i"
                $restoreParams[$logicalParam] = $logicalName
                $restoreParams[$physicalParam] = $physicalPath

                $moveClauses.Add("MOVE @$logicalParam TO @$physicalParam")
                $paramDecls.Add("@$logicalParam NVARCHAR(4000)")
                $paramDecls.Add("@$physicalParam NVARCHAR(4000)")
                $paramPassThrough.Add("@$logicalParam = @$logicalParam")
                $paramPassThrough.Add("@$physicalParam = @$physicalParam")
            }

            $withClause = "WITH REPLACE, " + ($moveClauses -join ', ')
            $paramDeclList = $paramDecls -join ', '
            $paramPassList = $paramPassThrough -join ', '

            Write-Output "[DOrc Ephemeral SQL] Restoring backup '$BackupFilePath' into '$databaseName' with isolated WITH MOVE paths..."
            $singleUserSql = @'
IF DB_ID(@dbName) IS NOT NULL
BEGIN
    DECLARE @sql NVARCHAR(MAX) = N'ALTER DATABASE ' + QUOTENAME(@dbName) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;';
    EXEC sys.sp_executesql @sql;
END
'@
            $restoreSql = @"
DECLARE @sql NVARCHAR(MAX) =
    N'RESTORE DATABASE ' + QUOTENAME(@dbName) + N' FROM DISK = @backupPath $withClause;';
EXEC sys.sp_executesql @sql, N'$paramDeclList', $paramPassList;
"@
            $multiUserSql = @'
IF DB_ID(@dbName) IS NOT NULL
BEGIN
    DECLARE @sql NVARCHAR(MAX) = N'ALTER DATABASE ' + QUOTENAME(@dbName) + N' SET MULTI_USER WITH ROLLBACK IMMEDIATE;';
    EXEC sys.sp_executesql @sql;
END
'@
            $restoreConnection = New-MasterSqlConnection -ServerInstance $SqlServerInstance -AllowUntrustedCertificate $allowUntrustedCert
            try {
                $restoreConnection.Open()

                Invoke-ParameterizedSqlCommand `
                    -Connection $restoreConnection `
                    -Query $singleUserSql `
                    -Parameters @{ dbName = $databaseName } `
                    -TimeoutSeconds $CommandTimeoutSeconds

                Invoke-ParameterizedSqlCommand `
                    -Connection $restoreConnection `
                    -Query $restoreSql `
                    -Parameters $restoreParams `
                    -TimeoutSeconds $CommandTimeoutSeconds
            }
            finally {
                $multiUserRestored = $false
                if ($restoreConnection.State -eq [System.Data.ConnectionState]::Open) {
                    try {
                        Invoke-ParameterizedSqlCommand `
                            -Connection $restoreConnection `
                            -Query $multiUserSql `
                            -Parameters @{ dbName = $databaseName } `
                            -TimeoutSeconds $CommandTimeoutSeconds
                        $multiUserRestored = $true
                    }
                    catch {
                        Write-Warning "[DOrc Ephemeral SQL] Primary connection MULTI_USER restore failed on '$databaseName'; retrying on fallback connection: $($_.Exception.Message)"
                    }
                }

                if ($restoreConnection.State -ne [System.Data.ConnectionState]::Closed) {
                    $restoreConnection.Close()
                }
                $restoreConnection.Dispose()

                if (-not $multiUserRestored) {
                    try {
                        Invoke-ParameterizedMasterQuery `
                            -ServerInstance $SqlServerInstance `
                            -Query $multiUserSql `
                            -Parameters @{ dbName = $databaseName } `
                            -TimeoutSeconds $CommandTimeoutSeconds `
                            -AllowUntrustedCertificate $allowUntrustedCert
                    }
                    catch {
                        Write-Warning "[DOrc Ephemeral SQL] Failed to restore MULTI_USER mode on '$databaseName': $($_.Exception.Message)"
                    }
                }
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($DacpacPath)) {
            if (-not (Test-Path -LiteralPath $DacpacPath -PathType Leaf)) {
                throw "Specified DacpacPath '$DacpacPath' does not exist."
            }

            if ([System.IO.Path]::IsPathRooted($SqlPackagePath) -or $SqlPackagePath.Contains('\') -or $SqlPackagePath.Contains('/')) {
                if (-not (Test-Path -LiteralPath $SqlPackagePath -PathType Leaf)) {
                    throw "Specified SqlPackagePath '$SqlPackagePath' does not exist."
                }
            }
            else {
                $resolvedCmd = Get-Command -Name $SqlPackagePath -CommandType Application -ErrorAction SilentlyContinue
                if (-not $resolvedCmd) {
                    throw "SqlPackage executable '$SqlPackagePath' was not found on PATH."
                }
            }

            $trustCertArg = if ($allowUntrustedCert) { 'True' } else { 'False' }
            Write-Output "[DOrc Ephemeral SQL] Publishing DACPAC '$DacpacPath' to '$databaseName'..."
            & $SqlPackagePath `
                /Action:Publish `
                /SourceFile:$DacpacPath `
                /TargetServerName:$SqlServerInstance `
                /TargetDatabaseName:$databaseName `
                /TargetEncryptConnection:True `
                /TargetTrustServerCertificate:$trustCertArg
            if ($LASTEXITCODE -ne 0) {
                throw "sqlpackage publish failed with exit code $LASTEXITCODE."
            }
        }
    }

    'destroy' {
        $destroySql = @'
IF DB_ID(@dbName) IS NOT NULL
BEGIN
    DECLARE @sql NVARCHAR(MAX) =
        N'ALTER DATABASE ' + QUOTENAME(@dbName) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; ' +
        N'DROP DATABASE ' + QUOTENAME(@dbName) + N';';
    EXEC sys.sp_executesql @sql;
END
'@
        Invoke-ParameterizedMasterQuery `
            -ServerInstance $SqlServerInstance `
            -Query $destroySql `
            -Parameters @{ dbName = $databaseName } `
            -TimeoutSeconds $CommandTimeoutSeconds `
            -AllowUntrustedCertificate $allowUntrustedCert

        Write-Output "[DOrc Ephemeral SQL] Destroyed (or confirmed absent) database '$databaseName' on '$SqlServerInstance'."
    }
}
