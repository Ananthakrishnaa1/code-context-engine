# Code Context Engine

Local-first C# and XAML code indexing, symbol-relationship retrieval, SQLite FTS5 search, context assembly, an operations API, and MCP tools. The implementation follows the supplied architecture's MVP path: it persists index data and performs incremental (hash-based) re-indexing, so requests query the index rather than rescan the repository.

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

Index and trace data is stored in `.code-context/code-context.db` relative to the working directory. Excluded directories include build outputs, dependency caches, and VCS metadata. Basic `.gitignore` and `.code-contextignore` patterns are honored, and a local watcher refreshes an indexed repository after C# or XAML changes. The engine parses C# source with Roslyn and safely parses XAML markup to index views, named elements, bindings, event handlers, and `x:Class` code-behind links. The storage and tool contracts remain language-neutral so additional analyzers can be added without changing the MCP surface.

When the registered folder contains a `.sln`, the engine loads a root-level (or deterministically selected) solution through Roslyn's `MSBuildWorkspace`, then loads any remaining discovered `.csproj` files. This resolves C# symbols using real project references, build properties, conditional-compilation constants, and all loaded target-framework contexts. Changes to project metadata automatically force C# semantic refreshes. The engine never builds or runs the repository. Folders without project metadata, or projects that MSBuild cannot load, remain indexable through the source-only Roslyn fallback.

The engine depends on three hosting seams: `IIndexStore`, `IIndexJobQueue`, and `ISourceSnapshotProvider`. Local mode supplies SQLite, an in-process background indexing worker, and registered local folders. A hosted deployment can replace those with PostgreSQL, a durable queue plus workers, and immutable Git commit snapshots without changing the MCP retrieval contract.

For reproducible local indexing, register a repository with `sourceMode` set to `GitCommit` and an optional `revision` (`HEAD`, branch, tag, or SHA). The engine resolves the local Git ref, archives that exact commit into a temporary isolated directory, indexes it, records the resolved SHA, and removes the temporary directory. It never contacts GitHub or Azure DevOps, and it intentionally excludes uncommitted files and Git submodules.
