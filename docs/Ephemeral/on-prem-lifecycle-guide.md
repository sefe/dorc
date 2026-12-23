# On-Prem Ephemeral Environments Lifecycle Guide

DOrc supports ephemeral environments across **hybrid cloud + on-premises estates** using the same TTL, tier-policy, and non-prod safety model as Catalog Terraform. On-prem workloads (SQL Server databases, Windows VMs with IIS / Windows Services, and single-instance ArgoCD / GitOps repositories) are orchestrated through standardized, idempotent PowerShell components.

---

## 1. Standardized Ephemeral PowerShell Contract

Whenever DOrc Monitor executes a PowerShell component for an ephemeral environment (during provisioning or teardown), it automatically injects the following **reserved lifecycle properties**:

| Property Name | Values / Format | Description |
| --- | --- | --- |
| `DOrcIsEphemeral` | `'true'` (stripped / absent on non-ephemeral runs) | Authoritative flag proving the target environment is ephemeral. Every ephemeral script **must** assert `$DOrcIsEphemeral -ieq 'true'`. |
| `DOrcEphemeralOperation` | `'provision'` \| `'destroy'` | Lifecycle phase currently executing. Enables single dual-mode idempotent scripts or dedicated teardown scripts. |
| `DOrcEphemeralEnvironmentName` | e.g. `Traveler-PR-412` | Full DOrc environment name. |
| `DOrcEphemeralEnvironmentSlug` | `^[a-z0-9][a-z0-9-]{1,48}$` | DNS-, path-, and identifier-safe lowercase slug derived from the environment name. Use this to namespace databases, directories, IIS sites, and GitOps paths. |
| `DOrcEphemeralEnvironmentTier` | e.g. `ephemeral`, `qa`, `dev`, `preprod` | Effective sizing tier (never a production tier). |
| `DOrcEphemeralBaseEnvironmentName` | e.g. `Traveler-Dev` | Non-production base environment from which configuration/secrets were inherited. |
| `DOrcEphemeralExpiresAtUtc` | ISO-8601 UTC timestamp | Current TTL expiry for labelling/auditing created resources. |
| `DOrcInheritedSharedHostNames` | Comma- or semicolon-delimited hostnames | Shared non-prod hosts inherited from the base environment. Ephemeral scripts **must refuse** to mutate or tear down any host listed here. |

> **Security Note:** All eight properties are registered in `TerraformDestroyOperationConstants.ReservedLifecycleProperties`. User parameter overrides and blueprint tier overrides cannot spoof or overwrite them.

---

## 2. Authoring Blueprints for On-Prem Workloads

An ephemeral blueprint (`EnvironmentTemplateApiModel`) declares up to three component lists:

1. **`ProvisionComponentIds`** — Components executed in order during spin-up (Terraform and/or PowerShell).
2. **`ValidationComponentIds`** — Optional post-provision smoke/health check components (executed once provisioning succeeds).
3. **`TeardownComponentIds`** *(optional)* — Explicit teardown components executed in **declared order** when the environment is torn down or expires.

### Two Authoring Patterns

- **Dual-Mode Idempotent Script (recommended for simple stacks):** Put the same PowerShell component in `ProvisionComponentIds` (and leave `TeardownComponentIds` empty, or list it explicitly). Branch on `$DOrcEphemeralOperation` (`provision` vs `destroy`).
- **Explicit Teardown Sequence (recommended for hybrid or multi-tier stacks):** Populate `TeardownComponentIds` with dedicated or dual-mode teardown components in the exact order resources must be drained (for example: GitOps app -> Windows VM IIS/service -> SQL Server database).

### Reference Playbooks

| Workload | Reference Script | Isolation Strategy |
| --- | --- | --- |
| On-Prem SQL Server Database | [`scripts/Invoke-EphemeralSqlServerDatabase.ps1`](scripts/Invoke-EphemeralSqlServerDatabase.ps1) | Dedicated database `ephemeral_<slug_underscored>` with optional DACPAC publish or backup restore; drops with `SET SINGLE_USER WITH ROLLBACK IMMEDIATE`. |
| On-Prem Windows VM (IIS / Services) | [`scripts/Invoke-EphemeralWindowsVmWorkload.ps1`](scripts/Invoke-EphemeralWindowsVmWorkload.ps1) | Isolated root `C:\Ephemeral\<slug>`, dedicated IIS App Pool & Website `ephemeral-<slug>`, optional Windows Service `DOrcEphemeral-<slug>`. |
| Single-Instance ArgoCD / GitOps Repo | [`scripts/Invoke-EphemeralArgoCdGitOps.ps1`](scripts/Invoke-EphemeralArgoCdGitOps.ps1) | Strict path isolation under `apps/ephemeral/<slug>/` rendering an isolated `Namespace` + ArgoCD `Application` with automated prune enabled. |

#### Example Portable Blueprint (`schemaVersion: "1.0"`)

```json
{
  "SchemaVersion": "1.0",
  "ProjectName": "Payments",
  "Name": "Payments On-Prem Hybrid Ephemeral",
  "Description": "SQL Server DB + Windows IIS worker + ArgoCD GitOps frontend",
  "DefaultTier": "ephemeral",
  "BaseEnvironmentName": "Payments-Dev",
  "DefaultTtlMinutes": 240,
  "MaxTtlMinutes": 1440,
  "ProvisionComponentNames": [
    "Payments-Shared-Infra-Terraform",
    "Payments-Ephemeral-SqlDb",
    "Payments-Ephemeral-Windows-IIS",
    "Payments-Ephemeral-ArgoCD"
  ],
  "ValidationComponentNames": [
    "Payments-Smoke-Tests"
  ],
  "TeardownComponentNames": [
    "Payments-Ephemeral-ArgoCD",
    "Payments-Ephemeral-Windows-IIS",
    "Payments-Ephemeral-SqlDb"
  ]
}
```

---

## 3. Reverse-Order Hybrid Teardown

DOrc's `EphemeralTeardownPlanner` guarantees safe, deterministic teardown ordering for hybrid (PowerShell + Terraform) environments:

1. **When `TeardownComponentIds` is specified:**
   - DOrc executes every declared `TeardownComponentIds` leaf component **first, in its exact declared order** with `DOrcEphemeralOperation=destroy` (and `DOrcIsEphemeral=true`).
   - Next, DOrc appends any remaining provisioned **Terraform** infrastructure components in **reverse provisioning order**, automatically skipping any component ID already executed in `TeardownComponentIds`.
   - This ensures application workloads (ArgoCD apps, IIS sites, Windows services, SQL databases) are cleanly drained before underlying Terraform infrastructure is destroyed.
2. **When `TeardownComponentIds` is empty:**
   - DOrc collects all provisioned leaf components (Terraform and PowerShell) and executes them in **reverse provisioning order** with `DOrcEphemeralOperation=destroy`.
3. **Unprovisioned environments:**
   - If provisioning never applied any component (`Provisioning` / `ProvisionFailed` with no durable applied components or Terraform inventory), teardown produces zero destroy batches and cleans up metadata safely.

---

## 4. Security & Blast-Radius Invariants

Every layer enforces defense-in-depth so ephemeral automation can never impact production or shared infrastructure:

1. **Monitor Hard-Blocks Destroy on Prod / Non-Ephemeral Environments**
   - DOrc Monitor refuses any destroy operation against environments marked `EnvironmentIsProd`, non-ephemeral environments, or blocked production tiers (`pr`, `dr`, `prd`, `live`, `prod`, `production`).
   - On non-ephemeral executions, `DOrcIsEphemeral` is stripped before script/runner execution.
2. **Shared-Host Guard**
   - `Invoke-EphemeralWindowsVmWorkload.ps1` parses `$DOrcInheritedSharedHostNames` (splitting on `,` and `;`) and aborts if `$TargetHostName` (FQDN or short hostname) matches any inherited shared host.
3. **GitOps Path Prefix & Traversal Guard**
   - `Invoke-EphemeralArgoCdGitOps.ps1` validates `$DOrcEphemeralEnvironmentSlug` against `^[a-z0-9][a-z0-9-]{1,48}$` (rejecting `..`, `/`, `\`, spaces, and uppercase).
   - Before every file write or deletion, it resolves `[System.IO.Path]::GetFullPath(...)` and verifies the target strictly resides beneath `<RepoRoot>\apps\ephemeral\`. Production and shared manifests in the same single-instance ArgoCD repo cannot be modified or deleted.
4. **SQL System Database & Base Database Guard**
   - `Invoke-EphemeralSqlServerDatabase.ps1` enforces the `ephemeral_<slug_underscored>` naming prefix, explicitly refuses `master`, `model`, `msdb`, `tempdb`, and refuses any target matching `$BaseDatabaseName`.
   - All T-SQL uses parameterized `@dbName` with `QUOTENAME(@dbName)` inside `sys.sp_executesql` — preventing SQL injection.
