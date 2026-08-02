# Code Context Engine

Local-first C# code indexing, symbol-relationship retrieval, SQLite FTS5 search, context assembly, an operations API, and MCP tools. The implementation follows the supplied architecture's MVP path: it persists index data and performs incremental (hash-based) re-indexing, so requests query the index rather than rescan the repository.

The server uses the stable v2 C# SDK (`ModelContextProtocol.AspNetCore` 2.0.0), with Streamable HTTP for the dashboard-hosted MCP endpoint and the same tool set over stdio.

## Run the management API and Streamable HTTP MCP endpoint

```bash
dotnet run --project CodeContextEngine
curl -X POST http://127.0.0.1:7071/api/dashboard/repositories \
  -H 'content-type: application/json' \
  -d '{"rootPath":"/absolute/path/to/repository"}'
curl -X POST http://127.0.0.1:7071/api/dashboard/repositories/1/reindex
```

In the dashboard, **Choose folder** opens the native folder dialog on the machine running the engine and fills the repository path. It is supported on macOS and Windows; Linux hosts need `zenity` installed.

The HTTP MCP endpoint is `http://127.0.0.1:7071/mcp`. It is intentionally loopback-only by default. It uses stateless Streamable HTTP, the recommended mode for retrieval tools that do not need server-initiated messages.

## Run over stdio

```bash
dotnet run --project CodeContextEngine -- --stdio
```

MCP tools: `search_code`, `find_symbol`, `find_references`, `get_related_files`, `get_dependency_chain`, `get_change_impact`, and `build_context`.

Index and trace data is stored in `.code-context/code-context.db` relative to the working directory. Excluded directories include build outputs, dependency caches, and VCS metadata. Basic `.gitignore` and `.code-contextignore` patterns are honored, and a local watcher refreshes an indexed repository after C# changes. The MVP parses C# source; the storage and tool contracts are intentionally language-neutral so additional analyzers can be added without changing the MCP surface.
