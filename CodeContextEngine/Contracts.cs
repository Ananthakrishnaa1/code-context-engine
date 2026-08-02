namespace CodeContextEngine;

public sealed record RepositoryRegistration(string RootPath, string? Name = null);
public sealed record RepositoryRecord(long Id, string Name, string RootPath, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc, DateTimeOffset? LastIndexedUtc, long IndexVersion);
public sealed record IndexJobRecord(long Id, long RepositoryId, string Kind, string Status, DateTimeOffset StartedUtc, DateTimeOffset? CompletedUtc, int FilesScanned, int FilesChanged, int FilesDeleted, string? Error);
public sealed record IndexResult(IndexJobRecord Job, RepositoryRecord Repository);
public sealed record SymbolRecord(long Id, long RepositoryId, long FileId, string Name, string QualifiedName, string Kind, string Path, int Line, string? Signature, string? RepositoryName = null, string? RepositoryRoot = null, string? AbsolutePath = null);
public sealed record RelationshipRecord(long Id, long RepositoryId, long SourceSymbolId, string TargetName, string Kind, string SourceQualifiedName, string SourcePath, string? RepositoryName = null, string? RepositoryRoot = null, string? SourceAbsolutePath = null);
public sealed record CodeSearchResult(string Path, string Snippet, double Score, DateTimeOffset LastIndexedUtc, string? RepositoryName = null, string? RepositoryRoot = null, string? AbsolutePath = null);
public sealed record ContextSnippet(string Path, string Content, double Score, int EstimatedTokens);
public sealed record ContextResult(string Repository, string Task, int TokenBudget, int EstimatedTokens, IReadOnlyList<ContextSnippet> Snippets, string Summary, string TraceId);
public sealed record QueryTraceRecord(string Id, long RepositoryId, string Tool, string Query, DateTimeOffset CreatedUtc, int CandidateCount, int SelectedCount, int EstimatedTokens, long LatencyMs, string DetailsJson);
public sealed record SessionRecord(string Id, long RepositoryId, string Task, DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc, string? PinnedSymbols);
public sealed record DashboardSummary(int RepositoryCount, long FileCount, long SymbolCount, long RelationshipCount, long FailedJobs, int ActiveSessions, DateTimeOffset? LastIndexedUtc);
public sealed record GraphResult(IReadOnlyList<SymbolRecord> Nodes, IReadOnlyList<RelationshipRecord> Edges);
public sealed record RepositorySelection(RepositoryRecord? Repository, string Query, int Confidence, IReadOnlyList<RepositoryMatch> Candidates, string Summary);
public sealed record RepositoryMatch(long RepositoryId, string Name, string RootPath, int Score, string Reason);

public interface ICodeContextEngine
{
    Task<RepositoryRecord> RegisterRepositoryAsync(RepositoryRegistration registration, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RepositoryRecord>> GetRepositoriesAsync(CancellationToken cancellationToken = default);
    Task<RepositorySelection> ResolveRepositoryAsync(string query, CancellationToken cancellationToken = default);
    Task<IndexResult> IndexAsync(long repositoryId, CancellationToken cancellationToken = default);
    Task<IndexResult> IndexPathAsync(string rootPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CodeSearchResult>> SearchCodeAsync(string? repositoryRoot, string query, int limit = 12, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SymbolRecord>> FindSymbolsAsync(string? repositoryRoot, string name, int limit = 20, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SymbolRecord>> FindReferencesAsync(string? repositoryRoot, string symbol, int limit = 50, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetRelatedFilesAsync(string? repositoryRoot, string path, int limit = 20, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RelationshipRecord>> GetDependencyChainAsync(string? repositoryRoot, string symbol, int depth = 3, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetChangeImpactAsync(string? repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);
    Task<ContextResult> BuildContextAsync(string? repositoryRoot, string task, int tokenBudget = 6000, string? sessionId = null, CancellationToken cancellationToken = default);
    Task<DashboardSummary> GetSummaryAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IndexJobRecord>> GetJobsAsync(long? repositoryId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QueryTraceRecord>> GetQueryTracesAsync(int limit = 50, CancellationToken cancellationToken = default);
    Task<GraphResult> GetGraphAsync(string repositoryRoot, string symbol, int depth = 2, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(CancellationToken cancellationToken = default);
    Task<bool> ClearSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}
