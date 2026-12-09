# DOrc API split deployment guide

## Runtime topology

DOrc now has two API processes:

- **`Dorc.Api`** is the primary, cross-platform API. It owns authentication,
  authorization, persistence, Graph directory access, orchestration, and the public
  HTTP contract.
- **`Dorc.Api.WindowsWorker`** is an optional Windows-only loopback service. It owns
  remote-registry access, service control/WMI-related operations, reboot, and SQL
  application-password reset impersonation.

The primary calls the worker only through `IWindowsWorkerClient`. The worker binds to
loopback, requires `X-Worker-Key`, and has no public network surface.

## Configuration

The primary configuration is environment-variable compatible. Nested keys use the
standard double-underscore form, for example
`WindowsWorker__Enabled=false`.

| Key | Linux | Windows MSI | Purpose |
|---|---|---|---|
| `AppSettings:AuthenticationScheme` | `OAuth` | `OAuth` | The only supported primary authentication scheme |
| `WindowsWorker:Enabled` | `false` | `true` | Selects the null or HTTP worker client |
| `WindowsWorker:Url` | Optional | `http://127.0.0.1:5005` | Loopback worker endpoint |
| `WindowsWorker:SharedKey` | Empty | MSI-provisioned secret | Shared primary-to-worker credential |

When the worker is disabled, Windows-only public operations remain present and, by
default, return HTTP 503 with `{"error":"windows_worker_unavailable","endpoint":"..."}`
via `WorkerUnavailableExceptionFilter`. Two `DaemonStatusController` endpoints catch
worker failures directly instead of letting them reach the filter:

- `PUT /DaemonStatus` (`PutDaemonState`) returns HTTP 503 with a JSON string error
  message.
- `GET /DaemonStatus/discover/{envName}` (`DiscoverDaemons`) returns HTTP 500 with a
  JSON string error message when the worker call fails (or HTTP 503 with a JSON string
  message when `PlatformNotSupportedException` is thrown).

## Linux deployment

Build from the repository root:

```bash
docker build -f src/Dorc.Api/Dockerfile -t dorc-api .
```

Run with the worker disabled and supply the normal SQL Server, OpenSearch, OAuth,
storage, and optional Kafka settings as environment variables:

```bash
docker run --rm -p 8080:8080 \
  -e ASPNETCORE_URLS=http://+:8080 \
  -e AppSettings__AuthenticationScheme=OAuth \
  -e AppSettings__OAuth2__Authority=https://login.microsoftonline.com/TENANT_ID/v2.0 \
  -e AppSettings__OAuth2__ApiResourceName=YOUR_API_APP_ID \
  -e AppSettings__OAuth2__ApiGlobalScope=YOUR_SCOPE \
  -e AppSettings__AadTenant=TENANT_ID \
  -e AppSettings__AadClientId=YOUR_GRAPH_CLIENT_ID \
  -e AppSettings__AadSecret=YOUR_GRAPH_CLIENT_SECRET \
  -e ConnectionStrings__DOrcConnectionString='YOUR_SQL_CONNECTION' \
  -e OpenSearchSettings__ConnectionUri='YOUR_OPENSEARCH_URI' \
  -e OpenSearchSettings__Username='YOUR_OPENSEARCH_USER' \
  -e OpenSearchSettings__Password='YOUR_OPENSEARCH_PASSWORD' \
  -e OpenSearchSettings__DeploymentResultIndex='YOUR_OPENSEARCH_INDEX' \
  -e WindowsWorker__Enabled=false \
  dorc-api
```

`GET /health/live` is unauthenticated and confirms that configuration, dependency
registration, and Kestrel startup completed. It does not test external SQL Server,
OpenSearch, Graph, or Kafka connectivity.

> **Azure DevOps note:** `AzureDevOpsServerWebClient` reads its Azure DevOps / Entra
> credentials directly from `appsettings.json` rather than environment variables. For
> deployments with Azure DevOps-backed projects, mount a configured `appsettings.json`
> into `/app/appsettings.json` (for example, `-v /path/to/appsettings.json:/app/appsettings.json:ro`)
> containing the required `AppSettings:AadTenant`, `AppSettings:AadClientId`, and
> `AppSettings:AadSecret` values.

## Entra ID migration

Create an app registration for the API and grant these Microsoft Graph application
permissions with tenant admin consent:

- `User.Read.All`
- `Group.Read.All`
- `GroupMember.Read.All`
- `Application.Read.All`

Provide the Graph client credentials via `AppSettings:AadTenant`,
`AppSettings:AadClientId`, and `AppSettings:AadSecret` so `PrincipalDirectory` can
query Microsoft Graph for directory search and ACL resolution.

Configure the API resource/scope and authority, then configure the UI client to request
that scope. Configure app roles named `Admin` and `PowerUser` (as applicable to the
installation) and assign them to the relevant users/groups. `Dorc.Api` accepts both
`scope` and Entra v2 `scp` scope claims and mirrors Entra `roles` claims to `role`
during token validation. The legacy `ActiveDirectoryRoles` settings are removed and no
longer affect authorization.

Existing installations whose `AccessControl.Sid` rows contain on-premises SIDs require
Entra Connect (or equivalent synchronization) so Graph exposes
`onPremisesSecurityIdentifier`.

**Cohort A - synchronized identities:** existing SID-based grants continue to resolve
through Graph.

**Cohort B - cloud-only identities:** on-premises SID rows cannot resolve. Recreate
those grants against Entra object IDs as part of the upgrade. This is an explicit hard
break rather than an ambiguous fallback.

Negotiate/WinAuth is no longer supported. Upgrade configuration to `OAuth` before
deploying the release train.

## Windows release train

The MSI installs and configures both processes. S-004 through S-008 must ship in the
same release: the primary routing changes must not be released without the worker
payload and configuration from S-008.

Parity evidence for registry, daemon, and password-reset behavior is maintained in
[`worker-parity-matrix.md`](worker-parity-matrix.md).
