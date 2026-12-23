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
    [int]$CommandTimeoutSeconds = 120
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

$databaseName = "ephemeral_$($DOrcEphemeralEnvironmentSlug.Replace('-', '_'))"

if ($databaseName -cnotmatch '^ephemeral_[a-z0-9_]{2,49}$') {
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

# ---------------------------------------------------------------------------
# 2. Parameterized SQL Helper (Zero SQL Injection)
# ---------------------------------------------------------------------------
function Invoke-ParameterizedMasterQuery {
    param(
        [Parameter(Mandatory)][string]$ServerInstance,
        [Parameter(Mandatory)][string]$Query,
        [Parameter(Mandatory)][hashtable]$Parameters,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )

    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = $ServerInstance
    $builder['Initial Catalog'] = 'master'
    $builder['Integrated Security'] = $true
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = $true

    $connection = New-Object System.Data.SqlClient.SqlConnection($builder.ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $Query
        $command.CommandTimeout = $TimeoutSeconds

        foreach ($entry in $Parameters.GetEnumerator()) {
            $sqlParam = $command.Parameters.Add("@$($entry.Key)", [System.Data.SqlDbType]::NVarChar, 256)
            $sqlParam.Value = [string]$entry.Value
        }

        [void]$command.ExecuteNonQuery()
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
            -TimeoutSeconds $CommandTimeoutSeconds

        Write-Output "[DOrc Ephemeral SQL] Ensured database '$databaseName' exists on '$SqlServerInstance'."

        if (-not [string]::IsNullOrWhiteSpace($BackupFilePath)) {
            if (-not (Test-Path -LiteralPath $BackupFilePath -PathType Leaf)) {
                throw "Specified BackupFilePath '$BackupFilePath' does not exist."
            }

            Write-Output "[DOrc Ephemeral SQL] Restoring backup '$BackupFilePath' into '$databaseName'..."
            $restoreSql = @'
DECLARE @sql NVARCHAR(MAX) =
    N'ALTER DATABASE ' + QUOTENAME(@dbName) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; ' +
    N'RESTORE DATABASE ' + QUOTENAME(@dbName) + N' FROM DISK = @backupPath WITH REPLACE; ' +
    N'ALTER DATABASE ' + QUOTENAME(@dbName) + N' SET MULTI_USER;';
EXEC sys.sp_executesql @sql, N'@backupPath NVARCHAR(4000)', @backupPath = @backupFile;
'@
            Invoke-ParameterizedMasterQuery `
                -ServerInstance $SqlServerInstance `
                -Query $restoreSql `
                -Parameters @{ dbName = $databaseName; backupFile = $BackupFilePath } `
                -TimeoutSeconds $CommandTimeoutSeconds
        }

        if (-not [string]::IsNullOrWhiteSpace($DacpacPath)) {
            if (-not (Test-Path -LiteralPath $DacpacPath -PathType Leaf)) {
                throw "Specified DacpacPath '$DacpacPath' does not exist."
            }

            Write-Output "[DOrc Ephemeral SQL] Publishing DACPAC '$DacpacPath' to '$databaseName'..."
            & $SqlPackagePath `
                /Action:Publish `
                /SourceFile:$DacpacPath `
                /TargetServerName:$SqlServerInstance `
                /TargetDatabaseName:$databaseName `
                /TargetTrustServerCertificate:True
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
            -TimeoutSeconds $CommandTimeoutSeconds

        Write-Output "[DOrc Ephemeral SQL] Destroyed (or confirmed absent) database '$databaseName' on '$SqlServerInstance'."
    }
}
