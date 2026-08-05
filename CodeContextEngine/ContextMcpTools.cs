using System.ComponentModel;
using ModelContextProtocol.Server;

namespace CodeContextEngine;

[McpServerToolType]
public sealed class ContextMcpTools(ICodeContextEngine engine)
{
    [McpServerTool(Name = "list_repositories", Title = "List indexed repositories")]
    [Description("Lists repositories currently indexed by Code Context Engine. Use when repository resolution is ambiguous.")]
    public Task<IReadOnlyList<RepositoryRecord>> ListRepositoriesAsync(CancellationToken cancellationToken = default) => engine.GetRepositoriesAsync(cancellationToken);

    [McpServerTool(Name = "resolve_repository", Title = "Select an indexed repository")]
    [Description("Finds the most likely registered repository for a symbol, source path, or natural-language task. Use this before another retrieval tool when more than one repository is indexed.")]
    public Task<RepositorySelection> ResolveRepositoryAsync(
        [Description("A symbol name, source path, or task that identifies the intended repository.")] string query,
        CancellationToken cancellationToken = default) => engine.ResolveRepositoryAsync(query, cancellationToken);

    [McpServerTool(Name = "search_code", Title = "Search indexed code")]
    [Description("Blends FTS5 keyword search with local semantic vector retrieval over indexed repositories. Pass repositoryRoot returned by resolve_repository when it is available; otherwise the server selects from the query. It never uses the AI client's current workspace path. Results include the indexed repository root and absolute file path: treat those as authoritative and do not substitute files from the client workspace.")]
    public Task<IReadOnlyList<CodeSearchResult>> SearchCodeAsync(
        [Description("Keywords or identifiers to find.")] string query,
        [Description("Maximum files to return, from 1 to 100.")] int limit = 12,
        [Description("Optional authoritative repository root returned by resolve_repository.")] string? repositoryRoot = null,
        CancellationToken cancellationToken = default) => engine.SearchCodeAsync(repositoryRoot, query, limit, cancellationToken);

    [McpServerTool(Name = "find_symbol", Title = "Find code symbols")]
    [Description("Finds indexed C# types, methods, and properties by name or qualified name. Results include the authoritative indexed repository root and absolute source path; do not replace them with same-named files from the client workspace.")]
    public Task<IReadOnlyList<SymbolRecord>> FindSymbolAsync(string name, int limit = 20, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.FindSymbolsAsync(repositoryRoot, name, limit, cancellationToken);

    [McpServerTool(Name = "find_references", Title = "Find indexed references")]
    [Description("Finds symbols with an indexed call, inheritance, or implementation relationship to a target name.")]
    public Task<IReadOnlyList<SymbolRecord>> FindReferencesAsync(string symbol, int limit = 50, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.FindReferencesAsync(repositoryRoot, symbol, limit, cancellationToken);

    [McpServerTool(Name = "get_related_files", Title = "Get related files")]
    [Description("Returns source files related through indexed symbol relationships to the given source file.")]
    public Task<IReadOnlyList<string>> GetRelatedFilesAsync(string path, int limit = 20, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.GetRelatedFilesAsync(repositoryRoot, path, limit, cancellationToken);

    [McpServerTool(Name = "get_dependency_chain", Title = "Get dependency chain")]
    [Description("Expands indexed call, inheritance, and implementation relationships from a symbol to a bounded depth.")]
    public Task<IReadOnlyList<RelationshipRecord>> GetDependencyChainAsync(string symbol, int depth = 3, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.GetDependencyChainAsync(repositoryRoot, symbol, depth, cancellationToken);

    [McpServerTool(Name = "get_change_impact", Title = "Get change impact")]
    [Description("Returns indexed files potentially affected by changes to the supplied source paths.")]
    public Task<IReadOnlyList<string>> GetChangeImpactAsync(IReadOnlyList<string> paths, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.GetChangeImpactAsync(repositoryRoot, paths, cancellationToken);

    [McpServerTool(Name = "build_context", Title = "Build ranked context")]
    [Description("Builds a token-bounded context bundle from the persistent index. Pass repositoryRoot returned by resolve_repository when it is available. The result includes a deterministic trace ID for dashboard inspection.")]
    public Task<ContextResult> BuildContextAsync(string task, int tokenBudget = 6000, string? sessionId = null, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.BuildContextAsync(repositoryRoot, task, tokenBudget, sessionId, cancellationToken);
}
