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
# 1. Security & Path-Traversal Guards
# ---------------------------------------------------------------------------
if ($DOrcIsEphemeral -ine 'true') {
    throw "Refusing to run: DOrcIsEphemeral must be 'true' (received '$DOrcIsEphemeral')."
}

if ([string]::IsNullOrWhiteSpace($DOrcEphemeralEnvironmentSlug) -or
    $DOrcEphemeralEnvironmentSlug -cnotmatch '^[a-z0-9][a-z0-9-]{1,48}$') {
    throw "Invalid DOrcEphemeralEnvironmentSlug '$DOrcEphemeralEnvironmentSlug'. Expected ^[a-z0-9][a-z0-9-]{1,48}$ (no path separators or traversal)."
}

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
        throw "git $($Arguments -join ' ') failed with exit code ${LASTEXITCODE}: $($output -join [Environment]::NewLine)"
    }
    return $output
}

function Assert-ContainmentUnderEphemeralRoot {
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$CandidatePath
    )

    $ephemeralRoot = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot (Join-Path 'apps' 'ephemeral'))).TrimEnd('\', '/')
    $ephemeralRootWithSep = $ephemeralRoot + [System.IO.Path]::DirectorySeparatorChar
    $resolvedCandidate = [System.IO.Path]::GetFullPath($CandidatePath)

    if (-not $resolvedCandidate.StartsWith($ephemeralRootWithSep, [System.StringComparison]::OrdinalIgnoreCase) -or
        $resolvedCandidate -ieq $ephemeralRoot) {
        throw "Path containment violation: '$resolvedCandidate' is not strictly inside '$ephemeralRootWithSep'."
    }

    return $resolvedCandidate
}

# ---------------------------------------------------------------------------
# 2. Clone or Update GitOps Repository
# ---------------------------------------------------------------------------
$clonePath = if (-not [string]::IsNullOrWhiteSpace($WorkingClonePath)) {
    [System.IO.Path]::GetFullPath($WorkingClonePath)
}
else {
    [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path ".dorc-argocd-gitops-$DOrcEphemeralEnvironmentSlug"))
}

if (Test-Path -LiteralPath (Join-Path $clonePath '.git') -PathType Container) {
    [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('fetch', 'origin', $GitBranch))
    [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('checkout', $GitBranch))
    [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('reset', '--hard', "origin/$GitBranch"))
}
else {
    if (Test-Path -LiteralPath $clonePath) {
        throw "WorkingClonePath '$clonePath' exists but is not a Git repository."
    }
    [void](Invoke-Git -Arguments @('clone', '--branch', $GitBranch, '--single-branch', $GitRepoUrl, $clonePath))
}

[void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('config', 'user.name', $GitAuthorName))
[void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('config', 'user.email', $GitAuthorEmail))

$relativeSlugDir = "apps/ephemeral/$DOrcEphemeralEnvironmentSlug"
$targetDir = Assert-ContainmentUnderEphemeralRoot `
    -RepoRoot $clonePath `
    -CandidatePath (Join-Path $clonePath (Join-Path 'apps' (Join-Path 'ephemeral' $DOrcEphemeralEnvironmentSlug)))

$appName = "ephemeral-$DOrcEphemeralEnvironmentSlug"
$namespaceName = "ephemeral-$DOrcEphemeralEnvironmentSlug"

Write-Output "[DOrc Ephemeral ArgoCD] Operation='$DOrcEphemeralOperation' Env='$DOrcEphemeralEnvironmentName' App='$appName' Path='$relativeSlugDir'"

# ---------------------------------------------------------------------------
# 3. Lifecycle Operations
# ---------------------------------------------------------------------------
switch ($DOrcEphemeralOperation.ToLowerInvariant()) {
    'provision' {
        if ([string]::IsNullOrWhiteSpace($SourceRepoUrl)) {
            throw "SourceRepoUrl is required when DOrcEphemeralOperation is 'provision'."
        }

        if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
            [void](New-Item -Path $targetDir -ItemType Directory -Force)
        }

        $namespaceFile = Assert-ContainmentUnderEphemeralRoot -RepoRoot $clonePath -CandidatePath (Join-Path $targetDir 'namespace.yaml')
        $applicationFile = Assert-ContainmentUnderEphemeralRoot -RepoRoot $clonePath -CandidatePath (Join-Path $targetDir 'application.yaml')

        $safeTier = if ($DOrcEphemeralEnvironmentTier) { $DOrcEphemeralEnvironmentTier } else { 'ephemeral' }
        $safeExpires = if ($DOrcEphemeralExpiresAtUtc) { $DOrcEphemeralExpiresAtUtc } else { '' }
        $safeBaseEnv = if ($DOrcEphemeralBaseEnvironmentName) { $DOrcEphemeralBaseEnvironmentName } else { '' }

        $namespaceYaml = @"
apiVersion: v1
kind: Namespace
metadata:
  name: $namespaceName
  labels:
    dorc.sefe.eu/ephemeral: "true"
    dorc.sefe.eu/slug: "$DOrcEphemeralEnvironmentSlug"
    dorc.sefe.eu/tier: "$safeTier"
  annotations:
    dorc.sefe.eu/environment-name: "$DOrcEphemeralEnvironmentName"
    dorc.sefe.eu/base-environment: "$safeBaseEnv"
    dorc.sefe.eu/expires-at-utc: "$safeExpires"
"@

        $applicationYaml = @"
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: $appName
  namespace: $ArgoCdNamespace
  labels:
    dorc.sefe.eu/ephemeral: "true"
    dorc.sefe.eu/slug: "$DOrcEphemeralEnvironmentSlug"
    dorc.sefe.eu/tier: "$safeTier"
  finalizers:
    - resources-finalizer.argocd.argoproj.io
spec:
  project: $ArgoCdProject
  source:
    repoURL: $SourceRepoUrl
    targetRevision: $SourceTargetRevision
    path: $SourcePath
  destination:
    server: $DestinationServer
    namespace: $namespaceName
  syncPolicy:
    automated:
      prune: true
      selfHeal: true
    syncOptions:
      - CreateNamespace=true
"@

        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($namespaceFile, $namespaceYaml, $utf8NoBom)
        [System.IO.File]::WriteAllText($applicationFile, $applicationYaml, $utf8NoBom)

        [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('add', '--', $relativeSlugDir))

        & git -C $clonePath diff --cached --quiet
        if ($LASTEXITCODE -eq 0) {
            Write-Output "[DOrc Ephemeral ArgoCD] No manifest changes for '$appName'; already up to date."
        }
        else {
            [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('commit', '-m', "chore(ephemeral): provision $appName"))
            [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('push', 'origin', $GitBranch))
            Write-Output "[DOrc Ephemeral ArgoCD] Committed and pushed manifests for '$appName'."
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
        if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
            Write-Output "[DOrc Ephemeral ArgoCD] Directory '$relativeSlugDir' already absent; idempotent no-op."
            return
        }

        $verifiedDir = Assert-ContainmentUnderEphemeralRoot -RepoRoot $clonePath -CandidatePath $targetDir
        Remove-Item -LiteralPath $verifiedDir -Recurse -Force

        [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('add', '-A', '--', $relativeSlugDir))

        & git -C $clonePath diff --cached --quiet
        if ($LASTEXITCODE -eq 0) {
            Write-Output "[DOrc Ephemeral ArgoCD] No Git changes after removing '$relativeSlugDir'; already pruned."
        }
        else {
            [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('commit', '-m', "chore(ephemeral): destroy $appName"))
            [void](Invoke-Git -WorkingDirectory $clonePath -Arguments @('push', 'origin', $GitBranch))
            Write-Output "[DOrc Ephemeral ArgoCD] Removed '$relativeSlugDir' and pushed so ArgoCD prunes '$appName'."
        }
    }
}
