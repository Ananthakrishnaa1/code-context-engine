# Code Context Engine

[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/) [![MCP](https://img.shields.io/badge/Model_Context_Protocol-MCP-1A73E8)](https://modelcontextprotocol.io/) [![Transport](https://img.shields.io/badge/Transport-Streamable_HTTP-0A7E8C)](https://modelcontextprotocol.io/specification/) [![Roslyn](https://img.shields.io/badge/Analysis-Roslyn-68217A)](https://github.com/dotnet/roslyn) [![SQLite + FTS5](https://img.shields.io/badge/Storage-SQLite_%2B_FTS5-003B57?logo=sqlite&logoColor=white)](https://www.sqlite.org/fts5.html) [![Status](https://img.shields.io/badge/Status-MVP-2E8B57)](#roadmap)

Local-first code intelligence for AI coding assistants.

Code Context Engine indexes C# repositories into a persistent symbol and relationship graph, then exposes focused retrieval tools through the Model Context Protocol (MCP). AI assistants can search, trace dependencies, understand change impact, and assemble token-bounded context without repeatedly reading an entire repository.

## Why it exists

Traditional document-only retrieval can find text, but it does not reliably explain how a codebase is connected. Code Context Engine combines full-text search with Roslyn-extracted symbols and relationships so retrieval is more precise, explainable, and useful for software changes.

## Architecture

```mermaid
flowchart LR
    A[ C# repository ] --> B[ Scanner ]
    B --> C[ Roslyn analyzer ]
    C --> D[ SQLite symbol graph + FTS5 ]
    D --> E[ Retrieval and ranking ]
    E --> F[ MCP tools ]
    F --> G[ Codex / Copilot Chat ]
    D --> H[ Local dashboard and query traces ]
```

The engine uses hash-based incremental indexing: unchanged files are skipped, changed files are re-analyzed, and deleted, ignored, unreadable, or oversized entries are removed from the persisted index. After the first index, a local file watcher automatically debounces `.cs` changes and refreshes the affected repository.

For an organization-wide Azure DevOps deployment that indexes approved `main` branches and serves authenticated MCP clients, see the [central-service implementation design](docs/AZURE_DEVOPS_CENTRAL_SERVICE_IMPLEMENTATION.md).

## See it in action

### 1. Dashboard overview

Open `http://127.0.0.1:7071/` to see the local operations dashboard. The overview brings the main health signals into one place:

![Code Context Engine dashboard showing repository health, registration, and indexed sources](docs/images/dashboard-overview.png)

- Repository, file, symbol, and relationship counts.
- Failed indexing jobs and active sessions.
- MCP endpoint status.
- Repository registration with **Choose folder** and **Register repository** actions.
- Last indexed timestamp and index version for every repository.
- Recent query traces with tool name, query, candidate count, and latency.

The dashboard is intended for operators and developers who want to confirm that a repository is indexed before asking an AI assistant to use it.

### 2. Ask Copilot Chat a code question

After enabling the `CodeContextEngine` server in Copilot Chat's Agent mode, ask a normal coding question and mention the server when you want to make the workflow explicit:

```text
Find where OrderService is implemented. Use code-context-engine.
```

The assistant discovers the enabled MCP tools, calls `find_symbol`, and returns the implementation file and line reference. The response can then be used as the starting point for follow-up questions about dependencies, tests, or change impact.

![Copilot Chat using Code Context Engine to locate and explain OrderService](docs/images/copilot-code-retrieval.png)

Typical flow:

```mermaid
sequenceDiagram
    participant User
    participant Copilot as Copilot Chat
    participant MCP as Code Context Engine
    participant Index as SQLite index
    User->>Copilot: Find where OrderService is implemented
    Copilot->>MCP: find_symbol(name: "OrderService")
    MCP->>Index: Search symbols
    Index-->>MCP: Matching symbols and source paths
    MCP-->>Copilot: File and line references
    Copilot-->>User: Explain the implementation
```

### 3. Select the tools available to chat

The MCP tool picker exposes the `CodeContextEngine` server and its tools. Enable the tools you want available to the default Agent:

![Copilot tool picker with CodeContextEngine and its retrieval tools enabled](docs/images/copilot-tool-picker.png)

| Tool | Use in chat |
| --- | --- |
| `search_code` | Find code by keywords or identifiers. |
| `resolve_repository` | Select the most likely repository for a symbol, path, or task. |
| `find_symbol` | Locate a type, method, property, or qualified symbol. |
| `find_references` | Find callers, implementations, and inheritance references. |
| `get_related_files` | Discover files connected to a source file. |
| `get_dependency_chain` | Follow a bounded dependency path. |
| `get_change_impact` | Identify likely files affected by a change. |
| `build_context` | Assemble ranked snippets within a token budget. |

Once the server is enabled, you can keep prompts natural. For example:

```text
Use the code context tools to identify the callers of OrderService.CancelAsync,
then summarize the tests that would need to change.
```

## `architecture.md` vs. Code Context Engine

An `architecture.md` file and Code Context Engine solve different context problems:

| | `architecture.md` | Code Context Engine |
| --- | --- | --- |
| Source | Human-authored documentation | Indexed repository source code |
| View | Curated, intentional architecture summary | Continuously searchable implementation view |
| Freshness | Changes only when someone edits the document | Updated by re-indexing changed files |
| Detail | Explains decisions, boundaries, and principles | Finds concrete symbols, calls, references, and files |
| Retrieval | The assistant reads a known document | The assistant queries MCP tools for task-specific context |
| Strength | Explains why the system is designed that way | Shows how the current code actually works |
| Limitation | Can become stale or omit implementation details | May not capture undocumented business intent |

### Example: understanding an order flow

An `architecture.md` file might contain this intentional design:

```text
Orders API
  -> OrderService
  -> OrderRepository
  -> Orders database
```

That tells an AI assistant the intended boundary and responsibility of each layer. It does not prove that the current code still follows the diagram.

The Context Engine can answer implementation questions against the indexed repository:

```text
find_symbol(name: "OrderService")
```

Example result:

```text
OrderService
  file: src/Orders/Application/OrderService.cs
  methods: CreateAsync, GetByIdAsync, CancelAsync
```

Then the assistant can ask:

```text
get_dependency_chain(symbol: "OrderService")
```

Example result:

```text
OrderService.CreateAsync
  -> IOrderRepository.AddAsync
  -> OrderRepository.AddAsync
  -> OrdersDbContext.Orders
```

If the implementation has drifted and now calls `PaymentGateway` directly, the engine exposes that current relationship even if `architecture.md` still shows the older design.

### Example: planning a change

Suppose the task is:

```text
Add a DiscountCode field to an order.
```

`architecture.md` may tell the assistant that orders are owned by the Orders service and persisted through a repository. The Context Engine can then find the concrete impact:

```text
get_change_impact(paths: [
  "src/Orders/Domain/Order.cs"
])
```

Example result:

```text
src/Orders/Application/OrderService.cs
src/Orders/Infrastructure/OrderRepository.cs
src/Orders/Api/OrdersController.cs
tests/Orders.Application.Tests/OrderServiceTests.cs
```

The document supplies architectural intent; the engine supplies the files and symbols that need inspection now.

They are complementary. Keep `architecture.md` for stable human decisions, system boundaries, and design rationale. Use Code Context Engine for current implementation questions such as locating a service, tracing dependencies, or estimating change impact. A strong AI workflow uses both: architecture documentation explains the intended design, while the engine verifies the code that exists today.

## Normal query vs. Code Context Engine query

The main difference is how much source code the AI needs to place in the prompt before it can answer.

| | Normal repository query | With Code Context Engine |
| --- | --- | --- |
| Discovery | The assistant reads many files or relies on a broad workspace search. | The engine searches its persisted index first. |
| Context sent to the model | Often includes unrelated files and repeated definitions. | Includes ranked files and snippets related to the task. |
| Typical request | “Review the repository and add order cancellation.” | `build_context(task: "Add order cancellation", tokenBudget: 6000)` |
| Context size | Potentially the entire repository or a large workspace slice. | Capped by the requested token budget. |
| Result | More input tokens and lower signal-to-noise ratio. | Fewer input tokens and more focused implementation context. |

### Illustrative savings

Suppose a repository-wide prompt would send approximately **120,000 tokens**, while the engine selects the relevant services, domain type, controller, repository, and tests in a **6,000-token** context bundle:

```text
Normal query:              120,000 tokens
With context engine:         6,000 tokens
Tokens avoided:            114,000 tokens
Reduction:                     95%
```

The saving is calculated as:

```text
(normal input - engine input) / normal input × 100
```

This is an illustration, not a guaranteed fixed percentage. Small repositories or broad architectural tasks may save less; large repositories and focused implementation tasks may save substantially more. The actual result depends on repository size, task complexity, selected `tokenBudget`, and the AI client’s own context handling.

The engine also records selected files, estimated tokens, candidate count, and latency in query traces so the savings can be measured for real requests in the dashboard.

## Capabilities

| Capability | What it provides |
| --- | --- |
| C# indexing | Source scanning with generated/build output exclusions. |
| Semantic analysis | Roslyn-resolved types, methods, properties, inheritance, implementations, and method calls. |
| Relationship graph | Calls, inheritance, implementation, and bounded dependency traversal. |
| Hybrid retrieval | SQLite FTS5 keyword search plus symbol and relationship lookup. |
| Context assembly | Ranked snippets constrained by an explicit token budget. |
| Explainability | Query traces with candidates, selected files, latency, and token estimates. |
| Operations dashboard | Repository registration, indexing status, health, traces, and sessions. |
| MCP integration | Streamable HTTP and stdio transports for local AI clients. |

## Quick start

### Requirements

- .NET SDK 9 or later
- A C# repository to index
- Codex or VS Code with GitHub Copilot Chat for MCP-assisted workflows

```bash
dotnet --version
```

### Start the engine

Run from the repository root and leave the process running:

```bash
dotnet run --project CodeContextEngine
```

| Service | URL |
| --- | --- |
| Dashboard | http://127.0.0.1:7071/ |
| MCP endpoint | http://127.0.0.1:7071/mcp |
| Health check | http://127.0.0.1:7071/health |

The server is bound to loopback by default.

### Register and index a repository

1. Open the dashboard.
2. Click **Choose folder**, or paste an absolute path.
3. Click **Register**.
4. Click **Re-index**.

After the first index, local `.cs` changes are picked up automatically (with a short debounce). **Re-index** remains useful when you change ignore rules or want to force an immediate refresh. Hashing ensures unchanged files are skipped.

The same workflow is available through the management API:

```bash
curl -X POST http://127.0.0.1:7071/api/dashboard/repositories \
  -H 'content-type: application/json' \
  -d '{"rootPath":"/absolute/path/to/repository"}'

curl -X POST http://127.0.0.1:7071/api/dashboard/repositories/1/reindex
```

## MCP tools

| Tool | Use it to |
| --- | --- |
| `search_code` | Search indexed source by keywords or identifiers. |
| `resolve_repository` | Identify the most likely indexed repository for a request. |
| `find_symbol` | Locate types, methods, and properties. |
| `find_references` | Find call, inheritance, and implementation references. |
| `get_related_files` | Discover files related to a source file. |
| `get_dependency_chain` | Traverse dependencies from a symbol to a bounded depth. |
| `get_change_impact` | Identify files potentially affected by a change. |
| `build_context` | Produce ranked, token-bounded snippets for an engineering task. |

MCP retrieval tools never use the AI client's current workspace path. When more than one repository is registered, the engine selects a clear best match from repository name, indexed symbols, and code search. Use `resolve_repository` to inspect the decision or `list_repositories` when it is ambiguous; then mention the repository name in the prompt. If evidence is tied or weak, the engine fails safely rather than searching the wrong codebase.

Every `search_code`, `find_symbol`, and relationship result includes the indexed repository name, its root path, and an absolute source path. AI clients must treat this returned source location as authoritative instead of assuming that a same-named file in the open workspace belongs to the indexed repository.

## Connect an AI client

### Codex

Keep the engine running, then add a global MCP server in **Settings → MCP servers → Add server**:

```text
Name: code-context-engine
URL:  http://127.0.0.1:7071/mcp
Transport: Streamable HTTP
```

Save, restart Codex, and type `/mcp` to confirm the connection.

Example prompts:

```text
Find where OrderService is implemented using Code Context Engine.
```

```text
Build context for adding authentication to this repository.
```

### GitHub Copilot Chat in VS Code

You can configure the server globally through **MCP: Add Server**, or create `.vscode/mcp.json` in the exact folder opened as the VS Code workspace:

```json
{
  "servers": {
    "code-context-engine": {
      "type": "http",
      "url": "http://127.0.0.1:7071/mcp"
    }
  }
}
```

Reload VS Code, run **MCP: List Servers**, start `code-context-engine`, and select **Agent** mode in Copilot Chat.

> A workspace-level `.vscode/mcp.json` is only discovered relative to the folder opened in VS Code. Choose **Global** in the MCP UI if you want the server available across workspaces.

### Enforce MCP-only repository research in VS Code

This repository includes a custom VS Code agent at [`.github/agents/code-context-research.agent.md`](.github/agents/code-context-research.agent.md). Select **Code Context Research** from the Copilot Chat agent picker for repository questions. Its tool set contains only `code-context-engine/*`, so Copilot cannot fall back to workspace search, file reads, terminal commands, or built-in codebase tools.

The agent is workspace-scoped by default. To use it in every VS Code workspace, copy the file to `~/.copilot/agents/`, or configure VS Code's `chat.agentFilesLocations` setting to include this repository's `.github/agents` folder. Ensure the `code-context-engine` MCP server is enabled globally; if it is unavailable, the agent reports that condition instead of searching the open workspace.

### Stdio mode

Use stdio when the client should launch the server process itself:

```bash
dotnet run --project CodeContextEngine -- --stdio
```

For local development, Streamable HTTP is usually more convenient because it keeps the dashboard and MCP endpoint available together.

## Data and security

The local index is stored at:

```text
CodeContextEngine/.code-context/code-context.db
```

The database is ignored by Git and remains on the local machine. It stores indexed source content to support local FTS retrieval, so treat `.code-context/code-context.db` as sensitive repository data. The default HTTP listener is loopback-only.

### Querying an index after the local repository is unavailable

After a repository has been successfully indexed, its original folder does **not** need to remain available for Code Context Engine to answer code questions. The local database stores the indexed symbols, relationships, search documents, and source content required to return implementation snippets and build context.

This means an MCP client can still use `find_symbol`, `search_code`, `find_references`, and `build_context` when the registered repository has been moved, deleted, or is on an unavailable drive. Results represent the **last successfully indexed version**: the engine cannot detect changes or re-index until the repository is available again, and a returned absolute source path may no longer exist on disk. Keep the indexed timestamp in mind when using those results.

For an extra local safeguard, set a dashboard write key before starting the server. Read-only dashboard endpoints and MCP retrieval remain available; repository registration, re-indexing, session deletion, and the native folder picker must include the header below.

```bash
export DashboardSecurity__AdminApiKey='choose-a-long-random-local-secret'
dotnet run --project CodeContextEngine

curl -X POST http://127.0.0.1:7071/api/dashboard/repositories/1/reindex \
  -H "X-Code-Context-Key: $DashboardSecurity__AdminApiKey"
```

Set `DashboardSecurity__AllowNativeFolderPicker=false` to disable the native picker entirely. Do not expose the endpoint publicly without deployment-specific authentication, authorization, TLS, and host policy.

## Troubleshooting

### Dashboard does not open

Check that the process is running and that port `7071` is reachable:

```bash
curl http://127.0.0.1:7071/health
```

If the port is already occupied, stop the existing engine process before starting another one.

### Codex or Copilot cannot connect

- Confirm the URL is exactly `http://127.0.0.1:7071/mcp`.
- Keep the .NET process running.
- Restart or reload the client after changing MCP configuration.
- Check that the client is configured for **Streamable HTTP**, not stdio.
- Confirm the health endpoint responds successfully.

### MCP server is not listed in VS Code

- Open the folder that contains `.vscode/mcp.json`.
- Run **Developer: Reload Window**.
- Run **MCP: List Servers**.
- Alternatively, run **MCP: Add Server** and select **Global**.
- Check that VS Code and Copilot Chat are current and that organizational policy permits MCP servers.

### No repository or symbol results

Register and index the correct repository. The watcher handles later C# changes automatically; use **Re-index** after changing `.gitignore` or `.code-contextignore`. The engine indexes C# (`.cs`) files, skips symlinks/reparse points and generated files, honors excluded directories plus basic ignore patterns, and enforces `MaximumFileBytes`.

### Folder picker fails

The native picker opens on the machine running the .NET process. If it cannot open, paste the repository's absolute path into the dashboard.

## Development

Build and verify the project:

```bash
dotnet build CodeContextEngine/CodeContextEngine.csproj
dotnet test CodeContextEngine.Tests/CodeContextEngine.Tests.csproj
```

GitHub Actions builds the engine, runs the regression tests, and checks NuGet vulnerability advisories. `CommerceMcpDemo.McpServer` is a reference-only starter supplied with the project design; its companion `CommerceMcpDemo.*` projects are not included in this repository, so it is intentionally excluded from the engine build and CI.

The reference architecture is documented in [Comprehensive_Code_Context_Engine_Architecture_Design_v2.docx](Comprehensive_Code_Context_Engine_Architecture_Design_v2.docx).

## Roadmap

- Semantic/vector retrieval alongside FTS5.
- Solution/project-aware analysis using MSBuildWorkspace (the current semantic compilation covers indexed C# source but does not load project-specific references).
- Cross-language analyzers.
- Rich graph visualization and comparative ranking experiments.
- Authentication, RBAC, encrypted-at-rest storage, audit retention policy, and enterprise deployment controls.

## Author

**Ananthakrishna A** · Senior Software Developer · [ananthakrishna.a@outlook.com](mailto:ananthakrishna.a@outlook.com)

## License

No license has been declared yet.
