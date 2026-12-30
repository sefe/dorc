<#
.SYNOPSIS
    Idempotent ephemeral lifecycle script for a single-instance ArgoCD / GitOps repository.

.DESCRIPTION
    Manages isolated ephemeral ArgoCD Application and Namespace manifests strictly
    under <RepoRoot>/apps/ephemeral/<slug>/ inside a shared GitOps repository.
    Enforces strict slug validation and canonical path prefix containment so
    production or shared manifests in the same repository can never be modified
    or deleted.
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
    [string]$GitRepoUrl,

    [Parameter()]
    [string]$GitBranch = 'main',

    [Parameter()]
    [string]$WorkingClonePath = '',

    [Parameter()]
    [string]$SourceRepoUrl = '',

    [Parameter()]
    [string]$SourcePath = 'deploy/k8s',

    [Parameter()]
    [string]$SourceTargetRevision = 'HEAD',

    [Parameter()]
    [string]$DestinationServer = 'https://kubernetes.default.svc',

    [Parameter()]
    [string]$DestinationNamespace = '',

    [Parameter()]
    [string]$ArgoCdProject = 'ephemeral',

    [Parameter()]
    [string]$ArgoCdNamespace = 'argocd',

    [Parameter()]
    [switch]$WaitForSync,

    [Parameter()]
    [int]$WaitTimeoutSeconds = 300,

    [Parameter()]
    [string]$GitAuthorName = 'DOrc Ephemeral Automation',

    [Parameter()]
    [string]$GitAuthorEmail = 'dorc-ephemeral@noreply.local'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# 1. Security, Input Validation & Path-Traversal Guards
# ---------------------------------------------------------------------------
if ($DOrcIsEphemeral -ine 'true') {
    throw "Refusing to run: DOrcIsEphemeral must be 'true' (received '$DOrcIsEphemeral')."
}

if ([string]::IsNullOrWhiteSpace($DOrcEphemeralEnvironmentSlug) -or
    $DOrcEphemeralEnvironmentSlug -cnotmatch '^[a-z0-9][a-z0-9-]{0,47}$') {
    throw "Invalid DOrcEphemeralEnvironmentSlug '$DOrcEphemeralEnvironmentSlug'. Expected ^[a-z0-9][a-z0-9-]{0,47}$ (no path separators or traversal)."
}

function Format-RedactedGitText {
    param([AllowEmptyString()][string]$Text)

    if ([string]::IsNullOrEmpty($Text)) {
        return $Text
    }
    return ($Text -replace '(?i)((?:https?|ssh)://)[^/\s@]+@', '$1***@')
}

function Assert-SafeGitRepoUrl {
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][string]$ParamName
    )

    if ([string]::IsNullOrWhiteSpace($Url)) {
        throw "$ParamName must not be empty."
    }
    if ($Url.StartsWith('-') -or
        $Url -match '(?i)^ext::' -or
        $Url -match '[\s\x00-\x1F\x7F]') {
        throw "Invalid $ParamName '$(Format-RedactedGitText $Url)': forbidden prefix, whitespace, or control characters."
    }
    if ($Url -notmatch '^(?i)(https://|ssh://|git@)') {
        throw "Invalid $ParamName '$(Format-RedactedGitText $Url)': only https://, ssh://, or git@ URLs are permitted."
    }
}

function Assert-SafeGitBranch {
    param([Parameter(Mandatory)][string]$Branch)

    if ([string]::IsNullOrWhiteSpace($Branch) -or
        $Branch.StartsWith('-') -or
        $Branch.Contains('..') -or
        $Branch -match '[\x00-\x1F\x7F]' -or
        $Branch -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._/-]{0,127}$') {
        throw "Invalid GitBranch '$Branch'. Expected ^[A-Za-z0-9][A-Za-z0-9._/-]{0,127}$ without '..' or leading '-'."
    }
}

function Assert-SafeYamlValue {
    param(
        [AllowEmptyString()][string]$Value,
        [Parameter(Mandatory)][string]$FieldName
    )

    if ($null -ne $Value -and $Value -match '[\r\n\x00-\x1F\x7F]') {
        throw "Invalid YAML value for '$FieldName': control characters and newlines are forbidden."
    }
}

function Format-YamlSingleQuotedScalar {
    param(
        [AllowEmptyString()][string]$Value,
        [Parameter(Mandatory)][string]$FieldName
    )

    Assert-SafeYamlValue -Value $Value -FieldName $FieldName
    $escaped = if ($null -eq $Value) { '' } else { $Value.Replace("'", "''") }
    return "'$escaped'"
}

function Assert-SafeNonProdDestinationNamespace {
    param(
        [Parameter(Mandatory)][string]$Namespace,
        [Parameter(Mandatory)][string]$Slug
    )

    Assert-SafeYamlValue -Value $Namespace -FieldName 'DestinationNamespace'
    if ($Namespace -cnotmatch '^[a-z0-9][a-z0-9-]{0,62}$') {
        throw "Invalid DestinationNamespace '$Namespace': must be a lowercase Kubernetes DNS label."
    }

    $blockedExact = @('prod', 'production', 'kube-system', 'kube-public', 'kube-node-lease', 'argocd', 'default')
    if (($blockedExact -contains $Namespace.ToLowerInvariant()) -or
        ($Namespace -match '(?i)(^|[-_])(prod|production)($|[-_])')) {
        throw "Refusing to target protected/production DestinationNamespace '$Namespace'."
    }

    $expectedExact = "ephemeral-$Slug"
    $expectedPrefix = "ephemeral-$Slug-"
    if ($Namespace -cne $expectedExact -and
        -not $Namespace.StartsWith($expectedPrefix, [System.StringComparison]::Ordinal)) {
        throw "Refusing DestinationNamespace '$Namespace': must be exact '$expectedExact' or start with '$expectedPrefix'."
    }
}

function Assert-SafeArgoCdProject {
    param([Parameter(Mandatory)][string]$Project)

    Assert-SafeYamlValue -Value $Project -FieldName 'ArgoCdProject'
    if ([string]::IsNullOrWhiteSpace($Project) -or
        $Project -cnotmatch '^[a-z0-9][a-z0-9-]{1,62}$') {
        throw "Invalid ArgoCdProject '$Project': expected ^[a-z0-9][a-z0-9-]{1,62}$."
    }

    $blockedProjects = @('default', 'prod', 'production', 'kube-system', 'argocd')
    if (($blockedProjects -contains $Project.ToLowerInvariant()) -or
        ($Project -match '(?i)(^|[-_])(prod|production)($|[-_])')) {
        throw "Refusing protected/production ArgoCdProject '$Project'."
    }
}

function Assert-SafeDestinationServer {
    param([Parameter(Mandatory)][string]$ServerUrl)

    Assert-SafeYamlValue -Value $ServerUrl -FieldName 'DestinationServer'
    if ([string]::IsNullOrWhiteSpace($ServerUrl) -or
        $ServerUrl -match '[\s\x00-\x1F\x7F]') {
        throw "Invalid DestinationServer '$ServerUrl': must not be empty or contain whitespace or control characters."
    }

    if ($ServerUrl -ceq 'https://kubernetes.default.svc') {
        return
    }

    $parsedUri = $null
    if (-not [System.Uri]::TryCreate($ServerUrl, [System.UriKind]::Absolute, [ref]$parsedUri) -or
        $parsedUri.Scheme -ine 'https' -or
        [string]::IsNullOrWhiteSpace($parsedUri.Host) -or
        -not [string]::IsNullOrEmpty($parsedUri.UserInfo)) {
        throw "Invalid DestinationServer '$ServerUrl': only 'https://kubernetes.default.svc' or valid https:// cluster URLs without embedded credentials are permitted."
    }

    if ($parsedUri.Host -match '(?i)(^|[.-])(prod|production)($|[.-])') {
        throw "Refusing production DestinationServer '$ServerUrl'."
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

    Assert-NotReparsePoint -PathToCheck $normBase

    if ($normTarget.Length -gt $normBase.Length) {
        $current = $normBase
        $rel = $normTarget.Substring($normBase.Length).Trim('\', '/')
        if (-not [string]::IsNullOrEmpty($rel)) {
            foreach ($segment in ($rel -split '[\\/]')) {
                if ([string]::IsNullOrEmpty($segment)) { continue }
                $current = Join-Path $current $segment
                Assert-NotReparsePoint -PathToCheck $current
            }
        }
    }
}

Assert-SafeGitRepoUrl -Url $GitRepoUrl -ParamName 'GitRepoUrl'
Assert-SafeGitBranch -Branch $GitBranch
Assert-SafeArgoCdProject -Project $ArgoCdProject
Assert-SafeDestinationServer -ServerUrl $DestinationServer

$effectiveDestinationNamespace = if (-not [string]::IsNullOrWhiteSpace($DestinationNamespace)) {
    $DestinationNamespace.Trim()
}
else {
    "ephemeral-$DOrcEphemeralEnvironmentSlug"
}
Assert-SafeNonProdDestinationNamespace -Namespace $effectiveDestinationNamespace -Slug $DOrcEphemeralEnvironmentSlug

function Invoke-Git {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter()][string]$WorkingDirectory = ''
    )

    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        $output = & git -C $WorkingDirectory @Arguments 2>&1
    }
    else {
        $output = & git @Arguments 2>&1
    }

    if ($LASTEXITCODE -ne 0) {
        $redactedArgs = Format-RedactedGitText ($Arguments -join ' ')
        $redactedOut = Format-RedactedGitText ($output -join [Environment]::NewLine)
        throw "git $redactedArgs failed with exit code ${LASTEXITCODE}: $redactedOut"
    }
    return $output
}

function Invoke-GitPushWithRetry {
    param(
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][string]$Branch,
        [Parameter()][int]$MaxAttempts = 3
    )

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        $output = & git -C $WorkingDirectory push -- origin "HEAD:refs/heads/$Branch" 2>&1
        if ($LASTEXITCODE -eq 0) {
            return
        }

        $redactedOut = Format-RedactedGitText ($output -join [Environment]::NewLine)
        if ($attempt -ge $MaxAttempts) {
            throw "git push failed after $MaxAttempts attempts: $redactedOut"
        }

        Write-Output "[DOrc Ephemeral ArgoCD] Push conflict on attempt $attempt/$MaxAttempts; rebasing on origin/$Branch and retrying..."
        $pullOutput = & git -C $WorkingDirectory pull --rebase -- origin $Branch 2>&1
        if ($LASTEXITCODE -ne 0) {
            & git -C $WorkingDirectory rebase --abort 2>&1 | Out-Null
            $redactedPull = Format-RedactedGitText ($pullOutput -join [Environment]::NewLine)
            throw "git pull --rebase failed during push retry: $redactedPull"
        }
    }
}

function Assert-ContainmentUnderEphemeralRoot {
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$CandidatePath
    )

    $resolvedRepoRoot = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
    $appsDir = [System.IO.Path]::GetFullPath((Join-Path $resolvedRepoRoot 'apps'))
    $ephemeralRoot = [System.IO.Path]::GetFullPath((Join-Path $appsDir 'ephemeral')).TrimEnd('\', '/')
    $ephemeralRootWithSep = $ephemeralRoot + [System.IO.Path]::DirectorySeparatorChar
    $resolvedCandidate = [System.IO.Path]::GetFullPath($CandidatePath)

    if (-not $resolvedCandidate.StartsWith($ephemeralRootWithSep, [System.StringComparison]::OrdinalIgnoreCase) -or
        $resolvedCandidate -ieq $ephemeralRoot) {
        throw "Path containment violation: '$resolvedCandidate' is not strictly inside '$ephemeralRootWithSep'."
    }

    Assert-NotReparsePoint -PathToCheck $resolvedRepoRoot
    Assert-NotReparsePoint -PathToCheck $appsDir
    Assert-NotReparsePoint -PathToCheck $ephemeralRoot
    Assert-NotReparsePoint -PathToCheck $resolvedCandidate

    return $resolvedCandidate
}

# ---------------------------------------------------------------------------
# 2. Clone or Update GitOps Repository
# ---------------------------------------------------------------------------
$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\', '/')
$allowedCloneRoot = [System.IO.Path]::GetFullPath((Join-Path $tempRoot 'dorc-ephemeral-gitops')).TrimEnd('\', '/')
$allowedCloneRootWithSep = $allowedCloneRoot + [System.IO.Path]::DirectorySeparatorChar

$clonePath = if (-not [string]::IsNullOrWhiteSpace($WorkingClonePath)) {
    [System.IO.Path]::GetFullPath($WorkingClonePath).TrimEnd('\', '/')
}
else {
    [System.IO.Path]::GetFullPath((Join-Path $allowedCloneRoot $DOrcEphemeralEnvironmentSlug)).TrimEnd('\', '/')
}

if (-not $clonePath.StartsWith($allowedCloneRootWithSep, [System.StringComparison]::OrdinalIgnoreCase) -or
    $clonePath -ieq $allowedCloneRoot) {
    throw "Invalid WorkingClonePath '$clonePath': must be strictly inside '$allowedCloneRootWithSep'."
}

Assert-NoReparsePointInPath -BasePath $tempRoot -TargetPath $clonePath

if (Test-Path -LiteralPath (Join-Path $clonePath '.git') -PathType Container) {
    Assert-NoReparsePointInPath -BasePath $tempRoot -TargetPath $clonePath
    $actualOriginUrl = ((Invoke-Git -WorkingDirectory $clonePath -Arguments @('remote', 'get-url', '--', 'origin')) -join '').Trim()
    if ($actualOriginUrl -ne $GitRepoUrl.Trim()) {
        throw "Existing clone at '$clonePath' has origin URL '$(Format-RedactedGitText $actualOriginUrl)' which does not match expected GitRepoUrl '$(Format-RedactedGitText $GitRepoUrl)'."
    }

    [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('fetch', '--', 'origin', $GitBranch))
    [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('checkout', $GitBranch, '--'))
    [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('reset', '--hard', "origin/$GitBranch"))
}
else {
    if (Test-Path -LiteralPath $clonePath) {
        throw "WorkingClonePath '$clonePath' exists but is not a Git repository."
    }
    $cloneParent = [System.IO.Path]::GetDirectoryName($clonePath)
    if (-not [string]::IsNullOrWhiteSpace($cloneParent) -and -not (Test-Path -LiteralPath $cloneParent -PathType Container)) {
        [void](New-Item -Path $cloneParent -ItemType Directory -Force)
    }
    Assert-NoReparsePointInPath -BasePath $tempRoot -TargetPath $clonePath
    [void](Invoke-Git -Arguments @('clone', '--branch', $GitBranch, '--single-branch', '--', $GitRepoUrl, $clonePath))
    Assert-NoReparsePointInPath -BasePath $tempRoot -TargetPath $clonePath
}

[void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('config', 'user.name', $GitAuthorName))
[void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('config', 'user.email', $GitAuthorEmail))

$relativeSlugDir = "apps/ephemeral/$DOrcEphemeralEnvironmentSlug"
$targetDir = Assert-ContainmentUnderEphemeralRoot `
    -RepoRoot $clonePath `
    -CandidatePath (Join-Path $clonePath (Join-Path 'apps' (Join-Path 'ephemeral' $DOrcEphemeralEnvironmentSlug)))

$appName = "ephemeral-$DOrcEphemeralEnvironmentSlug"
$namespaceName = $effectiveDestinationNamespace

Write-Output "[DOrc Ephemeral ArgoCD] Operation='$DOrcEphemeralOperation' Env='$DOrcEphemeralEnvironmentName' App='$appName' Namespace='$namespaceName' Path='$relativeSlugDir' Repo='$(Format-RedactedGitText $GitRepoUrl)'"

# ---------------------------------------------------------------------------
# 3. Lifecycle Operations
# ---------------------------------------------------------------------------
switch ($DOrcEphemeralOperation.ToLowerInvariant()) {
    'provision' {
        if ([string]::IsNullOrWhiteSpace($SourceRepoUrl)) {
            throw "SourceRepoUrl is required when DOrcEphemeralOperation is 'provision'."
        }
        Assert-SafeGitRepoUrl -Url $SourceRepoUrl -ParamName 'SourceRepoUrl'

        if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
            [void](New-Item -Path $targetDir -ItemType Directory -Force)
        }

        $namespaceFile = Assert-ContainmentUnderEphemeralRoot -RepoRoot $clonePath -CandidatePath (Join-Path $targetDir 'namespace.yaml')
        $applicationFile = Assert-ContainmentUnderEphemeralRoot -RepoRoot $clonePath -CandidatePath (Join-Path $targetDir 'application.yaml')

        $safeTier = if ($DOrcEphemeralEnvironmentTier) { $DOrcEphemeralEnvironmentTier } else { 'ephemeral' }
        $safeExpires = if ($DOrcEphemeralExpiresAtUtc) { $DOrcEphemeralExpiresAtUtc } else { '' }
        $safeBaseEnv = if ($DOrcEphemeralBaseEnvironmentName) { $DOrcEphemeralBaseEnvironmentName } else { '' }

        $qNamespaceName = Format-YamlSingleQuotedScalar -Value $namespaceName -FieldName 'DestinationNamespace'
        $qSlug = Format-YamlSingleQuotedScalar -Value $DOrcEphemeralEnvironmentSlug -FieldName 'DOrcEphemeralEnvironmentSlug'
        $qTier = Format-YamlSingleQuotedScalar -Value $safeTier -FieldName 'DOrcEphemeralEnvironmentTier'
        $qEnvName = Format-YamlSingleQuotedScalar -Value $DOrcEphemeralEnvironmentName -FieldName 'DOrcEphemeralEnvironmentName'
        $qBaseEnv = Format-YamlSingleQuotedScalar -Value $safeBaseEnv -FieldName 'DOrcEphemeralBaseEnvironmentName'
        $qExpires = Format-YamlSingleQuotedScalar -Value $safeExpires -FieldName 'DOrcEphemeralExpiresAtUtc'
        $qAppName = Format-YamlSingleQuotedScalar -Value $appName -FieldName 'AppName'
        $qArgoNs = Format-YamlSingleQuotedScalar -Value $ArgoCdNamespace -FieldName 'ArgoCdNamespace'
        $qArgoProject = Format-YamlSingleQuotedScalar -Value $ArgoCdProject -FieldName 'ArgoCdProject'
        $qSourceRepo = Format-YamlSingleQuotedScalar -Value $SourceRepoUrl -FieldName 'SourceRepoUrl'
        $qSourceRev = Format-YamlSingleQuotedScalar -Value $SourceTargetRevision -FieldName 'SourceTargetRevision'
        $qSourcePath = Format-YamlSingleQuotedScalar -Value $SourcePath -FieldName 'SourcePath'
        $qDestServer = Format-YamlSingleQuotedScalar -Value $DestinationServer -FieldName 'DestinationServer'

        $namespaceYaml = @"
apiVersion: v1
kind: Namespace
metadata:
  name: $qNamespaceName
  labels:
    dorc.sefe.eu/ephemeral: 'true'
    dorc.sefe.eu/slug: $qSlug
    dorc.sefe.eu/tier: $qTier
  annotations:
    dorc.sefe.eu/environment-name: $qEnvName
    dorc.sefe.eu/base-environment: $qBaseEnv
    dorc.sefe.eu/expires-at-utc: $qExpires
"@

        $applicationYaml = @"
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: $qAppName
  namespace: $qArgoNs
  labels:
    dorc.sefe.eu/ephemeral: 'true'
    dorc.sefe.eu/slug: $qSlug
    dorc.sefe.eu/tier: $qTier
  finalizers:
    - 'resources-finalizer.argocd.argoproj.io'
spec:
  project: $qArgoProject
  source:
    repoURL: $qSourceRepo
    targetRevision: $qSourceRev
    path: $qSourcePath
  destination:
    server: $qDestServer
    namespace: $qNamespaceName
  syncPolicy:
    automated:
      prune: true
      selfHeal: true
    syncOptions:
      - 'CreateNamespace=true'
"@

        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($namespaceFile, $namespaceYaml, $utf8NoBom)
        [System.IO.File]::WriteAllText($applicationFile, $applicationYaml, $utf8NoBom)

        [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('add', '--', $relativeSlugDir))

        & git -C $clonePath diff --cached --quiet
        if ($LASTEXITCODE -ne 0) {
            [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('commit', '-m', "chore(ephemeral): provision $appName"))
        }

        $aheadCount = [int](((Invoke-Git -WorkingDirectory $clonePath -Arguments @('rev-list', '--count', "origin/$GitBranch..HEAD")) -join '').Trim())
        if ($aheadCount -gt 0) {
            Invoke-GitPushWithRetry -WorkingDirectory $clonePath -Branch $GitBranch
            Write-Output "[DOrc Ephemeral ArgoCD] Committed and pushed manifests for '$appName'."
        }
        else {
            Write-Output "[DOrc Ephemeral ArgoCD] No manifest changes for '$appName'; already up to date."
        }

        if ($WaitForSync) {
            Write-Output "[DOrc Ephemeral ArgoCD] Waiting for ArgoCD application '$appName' to sync and become healthy..."
            & argocd app wait $appName --health --sync --timeout $WaitTimeoutSeconds
            if ($LASTEXITCODE -ne 0) {
                throw "argocd app wait for '$appName' failed with exit code $LASTEXITCODE."
            }
        }
    }

    'destroy' {
        if (Test-Path -LiteralPath $targetDir -PathType Container) {
            $verifiedDir = Assert-ContainmentUnderEphemeralRoot -RepoRoot $clonePath -CandidatePath $targetDir
            Remove-Item -LiteralPath $verifiedDir -Recurse -Force
        }

        [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('add', '-A', '--', $relativeSlugDir))

        $porcelain = ((Invoke-Git -WorkingDirectory $clonePath -Arguments @('status', '--porcelain', '--', $relativeSlugDir)) -join '').Trim()
        & git -C $clonePath diff --cached --quiet
        if ($LASTEXITCODE -ne 0 -or -not [string]::IsNullOrWhiteSpace($porcelain)) {
            [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('commit', '-m', "chore(ephemeral): destroy $appName"))
        }

        $aheadCount = [int](((Invoke-Git -WorkingDirectory $clonePath -Arguments @('rev-list', '--count', "origin/$GitBranch..HEAD")) -join '').Trim())
        if ($aheadCount -gt 0) {
            Invoke-GitPushWithRetry -WorkingDirectory $clonePath -Branch $GitBranch
            Write-Output "[DOrc Ephemeral ArgoCD] Removed '$relativeSlugDir' and pushed so ArgoCD prunes '$appName'."
        }
        else {
            Write-Output "[DOrc Ephemeral ArgoCD] Directory '$relativeSlugDir' already pruned and synced with origin/$GitBranch; idempotent no-op."
        }
    }
}
