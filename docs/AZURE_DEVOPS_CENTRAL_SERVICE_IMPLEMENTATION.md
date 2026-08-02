# Azure DevOps central Code Context Engine

## Purpose

Build a centrally hosted Code Context Engine that indexes the `main` branch of every approved Azure DevOps Git repository and serves that knowledge through one authenticated MCP endpoint.

An authenticated developer should be able to ask:

```text
How does CustomerProfileCreated flow from customer-service into billing-service?
```

The system resolves the relevant repositories, filters them by the caller's permissions, retrieves only current indexed `main` snapshots, and returns evidence with repository and commit SHA.

This is a shared-service evolution of the current local application. It is **not** a shared SQLite file and it is **not** a Git repository containing indexes.

## Scope

### First release

- Discover and index approved Azure DevOps Git repositories.
- Maintain one current index snapshot for `refs/heads/main` per repository.
- Re-index on every push to `main`.
- Serve multiple authenticated MCP clients through HTTPS.
- Support repository-scoped retrieval and evidence-backed cross-repository dependency discovery.
- Keep a commit-level audit record for every answer.

### Explicit non-goals

- Indexing feature branches, pull requests, or historical commits.
- Claiming arbitrary runtime relationships across separately deployed services.
- Write tools that modify Azure DevOps repositories or work items.

## Target architecture

```mermaid
flowchart LR
    A[Azure DevOps Git repositories\nmain branch] -->|git.push service hook| B[Webhook ingress]
    B --> C[Azure Service Bus\nindex request]
    C --> D[Index worker]
    D -->|ephemeral checkout at commit SHA| A
    D --> E[PostgreSQL + search index]
    D --> F[Blob Storage\noptional source snapshot]
    G[Authenticated Copilot / Codex / MCP clients] --> H[API gateway + Entra ID]
    H --> I[Global MCP server]
    I --> E
    I --> J[Audit + telemetry]
```

| Concern | Recommended Azure service |
| --- | --- |
| Public ingress and MCP API | Azure API Management + Azure Container Apps |
| MCP API | Container App hosting the ASP.NET Core MCP server |
| Index workers | Container Apps Jobs or a worker Container App |
| Durable queue | Azure Service Bus |
| Metadata, symbols, and relationships | Azure Database for PostgreSQL |
| Optional immutable source snapshots | Azure Blob Storage |
| Secrets and certificates | Azure Key Vault |
| User/workload identity | Microsoft Entra ID |
| Logs and metrics | Application Insights / Azure Monitor |

SQLite remains valid for local development and a small single-user server. Do not put a shared SQLite file on a network share.

## Data model

Make a commit an explicit part of every index record.

```text
Azure DevOps organization
  └─ Project
      └─ Repository
          └─ Branch (main)
              └─ IndexSnapshot (commit SHA, status, index time)
                  ├─ Files
                  ├─ Symbols
                  ├─ Relationships
                  └─ Search documents
```

| Table | Essential fields |
| --- | --- |
| `Repositories` | organization, project, Azure DevOps repository ID, name, clone URL, default branch, enabled flag |
| `IndexSnapshots` | repository ID, branch, commit SHA, status, started/completed time, analyzer version, failure reason |
| `Files`, `Symbols`, `Relationships` | Snapshot ID plus the existing local fields |
| `RepositoryDependencies` | Source repo/snapshot, target repo, relationship type, evidence path, confidence |
| `RepositoryAccess` | Principal/group, repository, access mode, sync time |
| `IndexJobs`, `QueryTraces` | Snapshot, user/client identity, selection reason, correlation ID |

Use a unique constraint on `(repository_id, branch, commit_sha)`. A duplicate webhook delivery must not create a duplicate index snapshot.

## Azure DevOps integration

### 1. Discover approved repositories

Run a catalog sync during bootstrap and on a schedule:

1. List Azure DevOps projects and Git repositories.
2. For each approved repository, resolve `refs/heads/main`.
3. Create/update the central catalog entry.
4. Queue an initial job for the resolved commit SHA.

Azure DevOps Git REST APIs expose repositories, commits, blobs, trees, and refs; the refs API queries branches. [Git REST API](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/) and [Refs – List](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/refs/list?view=azure-devops-rest-7.1).

Treat `main` as configurable, because some repositories use `master`, `trunk`, or a release branch.

### 2. Receive pushes to `main`

Create an Azure DevOps Service Hook/webhook subscription for `git.push`, filtered to `refs/heads/main` and every approved repository/project.

The ingestion endpoint must:

1. Accept the event and return `202 Accepted` quickly.
2. Validate the repository is catalogued and the ref is `main`.
3. Enqueue `{ organization, project, repositoryId, ref, newCommitSha, eventId }`.
4. Deduplicate by repository, branch, and commit SHA.
5. Resolve the authoritative ref/commit through the service's Azure DevOps identity before indexing.

Azure DevOps service hooks support `git.push`, including branch and repository filters, and webhooks can POST to an HTTP endpoint. [Service hook events](https://learn.microsoft.com/en-us/azure/devops/service-hooks/events?view=azure-devops) and [Service hooks overview](https://learn.microsoft.com/en-us/azure/devops/service-hooks/overview?view=azure-devops).

### 3. Index an immutable source snapshot

Workers receive a commit SHA, never only a mutable branch name. Each worker obtains exactly that commit in an isolated temporary directory, indexes it, publishes a complete snapshot atomically, and deletes the checkout.

| Pattern | Use when | Trade-off |
| --- | --- | --- |
| Central worker checkout | A platform-owned reader can access all approved repos | Simplest model; worker has broad read access. |
| Azure Pipelines indexing job | Source must stay inside Azure DevOps pipeline boundaries | Strong isolation; requires a standard template in each repo. |

Start with a central worker only for a controlled pilot. Use a dedicated read-only workload identity, never a developer PAT. Promote the pipeline pattern if source-access policy requires it.

## Authentication and authorization

### Indexing identity

Use a Microsoft Entra service principal or managed identity for catalog synchronization and source acquisition. Add it to Azure DevOps and grant read access only to approved projects/repositories. Microsoft recommends Entra tokens for production; service principals and managed identities are intended for automated workloads. [Azure DevOps REST authentication](https://learn.microsoft.com/en-us/azure/devops/integrate/how-to/call-rest-api?view=azure-devops) and [workload identity guidance](https://learn.microsoft.com/en-us/azure/devops/pipelines/library/add-devops-entra-service-connection?view=azure-devops).

Do not create a new integration with legacy Azure DevOps OAuth: new registrations are closed and the service is scheduled for removal in 2026. [Azure DevOps OAuth guidance](https://learn.microsoft.com/en-us/azure/devops/integrate/get-started/authentication/azure-devops-oauth?view=azure-devops).

### MCP client identity

Protect `/mcp` with Microsoft Entra ID and HTTPS. API Management validates JWTs; the service receives tenant, user, group, and client application claims.

Authorize every retrieval request before querying:

```text
authenticated user
  → repository resolver proposes candidates
  → authorization removes inaccessible repositories
  → retrieval runs only over authorized snapshots
```

Choose one access model before implementation:

| Model | Use |
| --- | --- |
| Synced Azure DevOps repository permissions | Highest fidelity; synchronize Azure DevOps group/repository permissions into `RepositoryAccess`. |
| Entra group mapping | Best initial model; map groups such as `CCE-orders-read` to repositories. |
| Broad engineering access | Only if all authenticated users may read every indexed repository. |

Never reveal the existence, path, symbol, or code of an unauthorized repository, including in repository-resolution candidates.

## MCP contract

Keep current retrieval tools but add central identity/version information.

| Tool | Purpose |
| --- | --- |
| `list_repositories` | Returns only repositories available to the caller. |
| `resolve_repository` | Resolves a repository from a task/symbol, filtered by access. |
| `search_code`, `find_symbol` | Accept repository and optional commit; default to latest indexed `main`. |
| `get_cross_repo_relationships` | Returns cross-repository edges with evidence and confidence. |
| `build_context` | Selects authorized snippets across one or more repositories within one budget. |
| `get_index_status` | Returns latest indexed SHA, freshness, and failure information. |

Example prompts:

```text
In orders-service, where is OrderCreated published and which repositories consume it?
```

```text
Prepare context to add a DiscountCode from orders-service through billing-service.
```

Every response should include repository name and indexed commit SHA.

## Cross-repository relationships

Centralizing indexes does not itself prove all runtime calls. The current engine resolves C# relationships inside one indexed source set. Implement cross-repository knowledge in levels:

1. **Declared build dependencies**: `.sln`, `.csproj`, `ProjectReference`, `PackageReference`, shared contract packages, and NuGet metadata.
2. **Integration contracts**: OpenAPI clients, message/event names, topics, queues, and approved configuration conventions.
3. **Service catalog**: repository → service name → owned APIs/events → deployment metadata.
4. **Runtime evidence later**: OpenTelemetry traces or API gateway events.

Persist the evidence type and confidence:

```text
orders-service --publishes Event:OrderCreated--> contracts
contracts --declares Event:OrderCreated--> billing-service
confidence: declared-contract
evidence: src/Events/OrderCreated.cs @ commit 4f2c...
```

Never report a relationship as a runtime call unless runtime telemetry confirms it.

## Required changes to this project

| Current local component | Central replacement |
| --- | --- |
| `EngineOptions.DatabasePath` | Central connection strings, catalog, Entra, and Blob settings. |
| `SqliteIndexStore` | `IIndexStore` with PostgreSQL implementation/migrations; retain SQLite for local mode. |
| Single process `_indexLock` | Service Bus jobs and database-backed repository/commit idempotency. |
| Folder registration and `NativeFolderPicker` | Azure DevOps catalog administration; disable native picker in production. |
| `FileSystemWatcher` | `git.push` webhook plus scheduled catalog/reconciliation worker. |
| Loopback MCP endpoint | HTTPS MCP behind API Management with Entra auth and rate limiting. |
| Local path repository selection | Organization/project/repository/branch/commit selection, filtered by authorization. |
| One-repository graph | Snapshot-scoped graph and cross-repository evidence tables. |

Create abstractions before changing infrastructure:

```csharp
public interface ISourceSnapshotProvider
{
    Task<SourceSnapshot> GetSnapshotAsync(AzureDevOpsRepository repository, string commitSha, CancellationToken ct);
}

public interface IIndexJobQueue
{
    Task EnqueueAsync(IndexRequest request, CancellationToken ct);
}

public interface IRepositoryAuthorizer
{
    Task<IReadOnlySet<long>> GetReadableRepositoriesAsync(ClaimsPrincipal user, CancellationToken ct);
}
```

## Delivery plan

### Phase 0 — decisions and proof of concept (1–2 weeks)

- Confirm Azure DevOps Services vs Server, Entra tenant, repository count, data classification, and residency requirements.
- Pick one project with 3–5 C# repositories.
- Verify a read-only workload identity can resolve refs and provide source at a SHA.
- Define the initial service-catalog format.

**Exit:** a worker indexes one known `main` SHA without a PAT in source/configuration.

### Phase 1 — central catalog and snapshots (2–4 weeks)

- Add PostgreSQL schema/migrations and snapshot-aware storage.
- Implement repository discovery and `main` catalog sync.
- Refactor indexing to accept a source snapshot rather than a user-selected folder.
- Publish snapshots atomically: readers see the last complete snapshot or the new one, never a partial index.
- Add operations dashboard: catalog, latest SHA, freshness, and job failures.

**Exit:** every pilot repo has a healthy indexed `main` SHA.

### Phase 2 — event-driven updates (2–3 weeks)

- Configure `git.push` hooks for `main`.
- Add Service Bus, retries, dead-lettering, deduplication, and reconciliation.
- Add queue-depth, index-latency, freshness, and failure-rate metrics.

**Exit:** one push produces one successful queryable snapshot within the agreed freshness SLO.

### Phase 3 — authenticated global MCP (2–4 weeks)

- Add Entra authentication in gateway/service.
- Implement repository authorization and access-filtered listing/resolution.
- Add client rate limits and immutable audit events.
- Pilot the global MCP URL in Copilot and Codex.

**Exit:** users with different access get correctly filtered results.

### Phase 4 — cross-repository knowledge (3–6 weeks)

- Populate declared build/integration contract dependencies.
- Add `get_cross_repo_relationships` and multi-repo `build_context`.
- Validate known flows with application teams.

**Exit:** the system explains a documented, evidence-backed multi-repo flow without exposing unauthorized source.

## Configuration example

Use Key Vault references for secrets; never commit credentials.

```json
{
  "CentralService": {
    "PublicBaseUrl": "https://code-context.contoso.com",
    "DefaultBranch": "refs/heads/main",
    "IndexFreshnessSloMinutes": 10
  },
  "AzureDevOps": {
    "Organization": "contoso",
    "Projects": ["Commerce", "Platform"],
    "CatalogSyncMinutes": 60
  },
  "Authentication": {
    "TenantId": "<entra-tenant-id>",
    "Audience": "api://code-context-engine"
  }
}
```

## Security requirements

- HTTPS only; no public unauthenticated `/mcp` endpoint.
- Managed identity/workload identity federation; no long-lived developer PATs.
- Read-only Azure DevOps access limited to approved repositories.
- Encrypted ephemeral workspace and deletion after indexing.
- Encryption, backups, and retention policy for source-bearing index data.
- No source, secrets, or sensitive paths in logs/error responses.
- Rate limits and hard limits on context size, result count, and cross-repo breadth.
- Audit authentication, authorization decision, repository/snapshot, tool, and correlation ID.
- Treat indexed code/comments as untrusted data, never executable instructions.

## Production acceptance criteria

- Every enabled repository has a latest `main` snapshot with visible commit SHA.
- Pushes to `main` meet the freshness SLO or create an actionable failed job.
- Clients cannot enumerate or retrieve unauthorized repositories.
- MCP answers identify repository and commit SHA.
- Duplicate webhook events do not duplicate snapshots.
- Failed indexing never replaces the last known-good snapshot.
- Cross-repository edges include evidence and confidence.
- Backup/restore and incident runbooks are tested.

## First decision

Start with a 3–5 repository pilot in one Azure DevOps project, a read-only Entra workload identity, PostgreSQL, Service Bus, and an internal-only MCP URL. Do not expand organization-wide or infer runtime topology until authorization, commit versioning, and webhook reliability are proven.
