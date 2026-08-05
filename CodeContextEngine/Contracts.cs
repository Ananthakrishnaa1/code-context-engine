namespace CodeContextEngine;

public enum RepositorySourceMode { WorkingTree, GitCommit }

public sealed record RepositoryRegistration(string RootPath, string? Name = null, RepositorySourceMode SourceMode = RepositorySourceMode.WorkingTree, string? Revision = null);
public sealed record RepositoryRecord(long Id, string Name, string RootPath, RepositorySourceMode SourceMode, string? RequestedRevision, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc, DateTimeOffset? LastIndexedUtc, string? LastIndexedRevision, long IndexVersion);
public sealed record IndexJobRecord(long Id, long RepositoryId, string Kind, string Status, DateTimeOffset StartedUtc, DateTimeOffset? CompletedUtc, int FilesScanned, int FilesChanged, int FilesDeleted, string? Error, string? SourceRevision = null);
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
public sealed record FileStructureMetric(string Path, int SymbolCount, int OutgoingRelationships, int IncomingRelationships, IReadOnlyList<string> Symbols);
public sealed record ModuleDependencyMetric(string SourceModule, string TargetModule, string Kind, int RelationshipCount);
public sealed record VisualizationData(IReadOnlyList<FileStructureMetric> Files, IReadOnlyList<ModuleDependencyMetric> ModuleDependencies);
public sealed record RepositorySelection(RepositoryRecord? Repository, string Query, int Confidence, IReadOnlyList<RepositoryMatch> Candidates, string Summary);
public sealed record RepositoryMatch(long RepositoryId, string Name, string RootPath, int Score, string Reason);
public sealed record SourceSnapshot(string RootPath, string? Revision = null, bool IsTemporary = false);
public sealed record IndexRequest(long RepositoryId, string Reason, DateTimeOffset RequestedUtc);

public interface IIndexStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<bool> IsHealthyAsync(CancellationToken cancellationToken);
    Task<RepositoryRecord> GetOrAddRepositoryAsync(RepositoryRegistration registration, CancellationToken cancellationToken);
    Task<RepositoryRecord?> GetRepositoryByRootAsync(string rootPath, CancellationToken cancellationToken);
    Task<RepositoryRecord?> GetRepositoryAsync(long id, CancellationToken cancellationToken);
    Task<IReadOnlyList<RepositoryRecord>> GetRepositoriesAsync(CancellationToken cancellationToken);
    Task<IndexJobRecord> CreateJobAsync(long repositoryId, CancellationToken cancellationToken);
    Task<FileState?> GetFileAsync(long repositoryId, string path, CancellationToken cancellationToken);
    Task<string?> GetProjectConfigurationHashAsync(long repositoryId, CancellationToken cancellationToken);
    Task SetProjectConfigurationHashAsync(long repositoryId, string? hash, CancellationToken cancellationToken);
    Task UpsertFileAsync(long repositoryId, IndexedFile file, CancellationToken cancellationToken);
    Task<bool> HasEmbeddingAsync(long repositoryId, string path, string model, CancellationToken cancellationToken);
    Task UpsertEmbeddingAsync(long repositoryId, string path, string model, IReadOnlyList<float> vector, CancellationToken cancellationToken);
    Task<int> DeleteMissingFilesAsync(long repositoryId, IReadOnlySet<string> paths, CancellationToken cancellationToken);
    Task<IndexJobRecord> CompleteJobAsync(IndexJobRecord job, int scanned, int changed, int deleted, Exception? error, string? sourceRevision, CancellationToken cancellationToken);
    Task<IReadOnlyList<CodeSearchResult>> SearchAsync(long repositoryId, string query, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<CodeSearchResult>> SearchSemanticAsync(long repositoryId, string model, IReadOnlyList<float> queryVector, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<SymbolRecord>> FindSymbolsAsync(long repositoryId, string name, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<SymbolRecord>> FindReferenceSymbolsAsync(long repositoryId, string target, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<RelationshipRecord>> GetRelationsAsync(long repositoryId, string sourceOrTarget, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<SymbolRecord>> GetSymbolsInPathsAsync(long repositoryId, IReadOnlyCollection<string> paths, CancellationToken cancellationToken);
    Task<string?> GetFileContentAsync(long repositoryId, string path, CancellationToken cancellationToken);
    Task TraceAsync(QueryTraceRecord trace, CancellationToken cancellationToken);
    Task<DashboardSummary> GetSummaryAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<FileStructureMetric>> GetFileStructureMetricsAsync(long repositoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<(string SourcePath, string TargetPath, string Kind, int RelationshipCount)>> GetResolvedFileDependenciesAsync(long repositoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<IndexJobRecord>> GetJobsAsync(long? repositoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<QueryTraceRecord>> GetTracesAsync(int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(CancellationToken cancellationToken);
    Task UpsertSessionAsync(SessionRecord session, CancellationToken cancellationToken);
    Task<bool> ClearSessionAsync(string id, CancellationToken cancellationToken);
}

public interface IIndexJobQueue
{
    Task EnqueueAsync(IndexRequest request, CancellationToken cancellationToken = default);
}

public interface ISourceSnapshotProvider
{
    Task<SourceSnapshot> GetSnapshotAsync(RepositoryRecord repository, CancellationToken cancellationToken = default);
    ValueTask ReleaseSnapshotAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default);
}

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
    Task<VisualizationData> GetVisualizationDataAsync(string repositoryRoot, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IndexJobRecord>> GetJobsAsync(long? repositoryId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QueryTraceRecord>> GetQueryTracesAsync(int limit = 50, CancellationToken cancellationToken = default);
    Task<GraphResult> GetGraphAsync(string repositoryRoot, string symbol, int depth = 2, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(CancellationToken cancellationToken = default);
    Task<bool> ClearSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}
