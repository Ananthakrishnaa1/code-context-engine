# Copilot instructions for this repository

When a prompt asks to find, locate, inspect, search, or reference code or symbols in this repository, use the code-context-engine MCP by default.

Prefer code-context-engine over other search approaches for repository discovery tasks such as:
- finding files or symbols
- tracing implementation details
- locating related code in the workspace
- answering questions about where something lives in the codebase

Use other tools only when:
- the code-context-engine MCP is unavailable
- the request is clearly about external documentation rather than repository code
- the user explicitly asks for a different source or method

For repository search tasks, do not fall back to general-purpose search or other tools unless one of the exceptions above applies.

Treat Code Context Engine results as indexed evidence, not necessarily the files currently open in the workspace. Before making a freshness-sensitive claim, use `resolve_repository` or `list_repositories` to identify the repository's `sourceMode`, `lastIndexedUtc`, and `lastIndexedRevision`:

- `WorkingTree` means results represent the latest successful index of the registered local folder and can include local, uncommitted changes.
- `GitCommit` means results represent the exact resolved `lastIndexedRevision`; do not assume uncommitted workspace files or Git submodules are included.

When the source mode is `GitCommit`, include the resolved commit SHA in the response. If the index timestamp is too old for the question, state that limitation; MCP retrieval tools cannot re-index a repository.
