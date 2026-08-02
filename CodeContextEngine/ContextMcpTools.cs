using System.ComponentModel;
using ModelContextProtocol.Server;

namespace CodeContextEngine;

[McpServerToolType]
public sealed class ContextMcpTools(ICodeContextEngine engine)
{
    [McpServerTool(Name = "search_code", Title = "Search indexed code")]
    [Description("Performs a full-text search over a registered repository's persisted code index. Register and index the repository before searching.")]
    public Task<IReadOnlyList<CodeSearchResult>> SearchCodeAsync(
        [Description("Keywords or identifiers to find.")] string query,
        [Description("Optional absolute path of a registered repository. Omit when exactly one repository is registered.")] string? repositoryRoot = null,
        [Description("Maximum files to return, from 1 to 100.")] int limit = 12,
        CancellationToken cancellationToken = default) => engine.SearchCodeAsync(repositoryRoot, query, limit, cancellationToken);

    [McpServerTool(Name = "find_symbol", Title = "Find code symbols")]
    [Description("Finds indexed C# types, methods, and properties by name or qualified name.")]
    public Task<IReadOnlyList<SymbolRecord>> FindSymbolAsync(string name, string? repositoryRoot = null, int limit = 20, CancellationToken cancellationToken = default) => engine.FindSymbolsAsync(repositoryRoot, name, limit, cancellationToken);

    [McpServerTool(Name = "find_references", Title = "Find indexed references")]
    [Description("Finds symbols with an indexed call, inheritance, or implementation relationship to a target name.")]
    public Task<IReadOnlyList<SymbolRecord>> FindReferencesAsync(string symbol, string? repositoryRoot = null, int limit = 50, CancellationToken cancellationToken = default) => engine.FindReferencesAsync(repositoryRoot, symbol, limit, cancellationToken);

    [McpServerTool(Name = "get_related_files", Title = "Get related files")]
    [Description("Returns source files related through indexed symbol relationships to the given source file.")]
    public Task<IReadOnlyList<string>> GetRelatedFilesAsync(string path, string? repositoryRoot = null, int limit = 20, CancellationToken cancellationToken = default) => engine.GetRelatedFilesAsync(repositoryRoot, path, limit, cancellationToken);

    [McpServerTool(Name = "get_dependency_chain", Title = "Get dependency chain")]
    [Description("Expands indexed call, inheritance, and implementation relationships from a symbol to a bounded depth.")]
    public Task<IReadOnlyList<RelationshipRecord>> GetDependencyChainAsync(string symbol, string? repositoryRoot = null, int depth = 3, CancellationToken cancellationToken = default) => engine.GetDependencyChainAsync(repositoryRoot, symbol, depth, cancellationToken);

    [McpServerTool(Name = "get_change_impact", Title = "Get change impact")]
    [Description("Returns indexed files potentially affected by changes to the supplied source paths.")]
    public Task<IReadOnlyList<string>> GetChangeImpactAsync(IReadOnlyList<string> paths, string? repositoryRoot = null, CancellationToken cancellationToken = default) => engine.GetChangeImpactAsync(repositoryRoot, paths, cancellationToken);

    [McpServerTool(Name = "build_context", Title = "Build ranked context")]
    [Description("Builds a token-bounded context bundle from the persistent index. The result includes a deterministic trace ID for dashboard inspection.")]
    public Task<ContextResult> BuildContextAsync(string task, string? repositoryRoot = null, int tokenBudget = 6000, string? sessionId = null, CancellationToken cancellationToken = default) => engine.BuildContextAsync(repositoryRoot, task, tokenBudget, sessionId, cancellationToken);
}
