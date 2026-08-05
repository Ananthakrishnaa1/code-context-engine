using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Build.Locator;
using Microsoft.Extensions.Options;

namespace CodeContextEngine;

/// <summary>Indexes C# and XAML into a persistent symbol graph and assembles bounded, task-focused context.</summary>
public sealed class CodeContextEngineService(IIndexStore store, ISourceSnapshotProvider sourceSnapshots, IEmbeddingProvider embeddings, IOptions<EngineOptions> options, ILogger<CodeContextEngineService> logger) : ICodeContextEngine
{
    private readonly EngineOptions _options = options.Value;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private static readonly object MsBuildRegistrationLock = new();

    public async Task<RepositoryRecord> RegisterRepositoryAsync(RepositoryRegistration registration, CancellationToken cancellationToken = default) =>
        await store.GetOrAddRepositoryAsync(registration, cancellationToken);

    public Task<IReadOnlyList<RepositoryRecord>> GetRepositoriesAsync(CancellationToken cancellationToken = default) => store.GetRepositoriesAsync(cancellationToken);

    public async Task<RepositorySelection> ResolveRepositoryAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("A repository-selection query is required.", nameof(query));
        var candidates = await ScoreRepositoriesAsync(query, cancellationToken);
        var selected = SelectCandidate(candidates);
        return new RepositorySelection(selected?.Repository, query, selected?.Score ?? 0, candidates.Select(candidate => new RepositoryMatch(candidate.Repository.Id, candidate.Repository.Name, candidate.Repository.RootPath, candidate.Score, candidate.Reason)).ToArray(), selected is null ? "No unambiguous repository match was found. Mention the repository name in the request." : $"Selected {selected.Repository.Name} from indexed repository evidence.");
    }

    public async Task<IndexResult> IndexPathAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        var repository = await RegisterRepositoryAsync(new RepositoryRegistration(rootPath), cancellationToken);
        return await IndexAsync(repository.Id, cancellationToken);
    }

    public async Task<IndexResult> IndexAsync(long repositoryId, CancellationToken cancellationToken = default)
    {
        await _indexLock.WaitAsync(cancellationToken);
        IndexJobRecord? job = null;
        SourceSnapshot? snapshot = null;
        var scanned = 0;
        var changed = 0;
        var deleted = 0;
        try
        {
            var repository = await store.GetRepositoryAsync(repositoryId, cancellationToken)
                ?? throw new KeyNotFoundException($"Repository {repositoryId} is not registered.");
            job = await store.CreateJobAsync(repositoryId, cancellationToken);

            snapshot = await sourceSnapshots.GetSnapshotAsync(repository, cancellationToken);
            var sources = await ReadSourceFilesAsync(snapshot.RootPath, cancellationToken);
            scanned = sources.Count;
            var projectMetadata = await ReadProjectMetadataAsync(snapshot.RootPath, cancellationToken);
            var previousProjectConfigurationHash = await store.GetProjectConfigurationHashAsync(repositoryId, cancellationToken);
            var refreshCSharpForProjectChange = !string.Equals(previousProjectConfigurationHash, projectMetadata.Hash, StringComparison.Ordinal);
            var semanticModels = await CreateSemanticModelsAsync(snapshot.RootPath, sources, projectMetadata, cancellationToken);
            var xamlDocuments = sources.Where(IsXamlSource).ToDictionary(source => source.RelativePath, ParseXamlDocument, StringComparer.OrdinalIgnoreCase);
            var codeBehindXaml = xamlDocuments.Values
                .Where(document => document.ClassName is not null)
                .ToDictionary(document => document.CodeBehindPath, StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = await store.GetFileAsync(repositoryId, source.RelativePath, cancellationToken);
                var needsEmbedding = embeddings.IsEnabled && !await store.HasEmbeddingAsync(repositoryId, source.RelativePath, embeddings.Model, cancellationToken);
                // Code-behind symbols carry a relationship to their paired XAML file. Rebuild every conventional
                // code-behind file even when its hash is unchanged so adding, removing, or editing markup cannot
                // leave a stale link behind.
                if (existing?.Hash == source.Hash && !IsXamlCodeBehind(source) && !codeBehindXaml.ContainsKey(source.RelativePath)
                    && (!IsCSharpSource(source) || !refreshCSharpForProjectChange) && !needsEmbedding) continue;

                var symbols = IsCSharpSource(source)
                    ? ExtractSymbols(semanticModels[source.RelativePath], codeBehindXaml.GetValueOrDefault(source.RelativePath))
                    : ExtractXamlSymbols(xamlDocuments[source.RelativePath]);
                await store.UpsertFileAsync(repositoryId, new IndexedFile(source.RelativePath, source.Hash, source.LastWriteUtc, source.Content, symbols), cancellationToken);
                await IndexEmbeddingAsync(repositoryId, source, cancellationToken);
                changed++;
            }

            // Only successfully readable, eligible sources are kept. This removes stale entries when a file is deleted,
            // ignored, unreadable, or grows beyond the configured safety limit.
            deleted = await store.DeleteMissingFilesAsync(repositoryId, sources.Select(source => source.RelativePath).ToHashSet(StringComparer.Ordinal), cancellationToken);
            await store.SetProjectConfigurationHashAsync(repositoryId, projectMetadata.Hash, cancellationToken);
            var completed = await store.CompleteJobAsync(job, scanned, changed, deleted, null, snapshot.Revision, cancellationToken);
            var refreshed = await store.GetRepositoryAsync(repositoryId, cancellationToken) ?? throw new InvalidOperationException("Repository disappeared after indexing.");
            logger.LogInformation("Indexed {Repository}: {Scanned} scanned, {Changed} changed, {Deleted} removed.", repository.Name, scanned, changed, deleted);
            return new IndexResult(completed, refreshed);
        }
        catch (Exception exception) when (job is not null)
        {
            var completed = await store.CompleteJobAsync(job, scanned, changed, deleted, exception, snapshot?.Revision, CancellationToken.None);
            var repository = await store.GetRepositoryAsync(job.RepositoryId, CancellationToken.None)
                ?? throw new InvalidOperationException("Repository disappeared while its failed job was recorded.", exception);
            throw new IndexingFailedException(completed, repository, exception);
        }
        finally
        {
            if (snapshot is not null)
                try { await sourceSnapshots.ReleaseSnapshotAsync(snapshot, CancellationToken.None); }
                catch (Exception exception) { logger.LogWarning(exception, "Unable to release source snapshot {Snapshot}.", snapshot.RootPath); }
            _indexLock.Release();
        }
    }

    public async Task<IReadOnlyList<CodeSearchResult>> SearchCodeAsync(string? repositoryRoot, string query, int limit = 12, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, query, cancellationToken); var clock = Stopwatch.StartNew();
        var result = (await HybridSearchAsync(repository.Id, query, limit, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
        await TraceAsync(repository.Id, "search_code", query, result.Length, result.Length, 0, clock.ElapsedMilliseconds, new { limit }, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<SymbolRecord>> FindSymbolsAsync(string? repositoryRoot, string name, int limit = 20, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, name, cancellationToken); var clock = Stopwatch.StartNew();
        var result = (await store.FindSymbolsAsync(repository.Id, name, limit, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
        await TraceAsync(repository.Id, "find_symbol", name, result.Length, result.Length, 0, clock.ElapsedMilliseconds, new { limit }, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<SymbolRecord>> FindReferencesAsync(string? repositoryRoot, string symbol, int limit = 50, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, symbol, cancellationToken); var clock = Stopwatch.StartNew();
        var result = (await store.FindReferenceSymbolsAsync(repository.Id, symbol, limit, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
        await TraceAsync(repository.Id, "find_references", symbol, result.Length, result.Length, 0, clock.ElapsedMilliseconds, new { limit }, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<string>> GetRelatedFilesAsync(string? repositoryRoot, string path, int limit = 20, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, path, cancellationToken); var clock = Stopwatch.StartNew();
        var normalizedPath = path.Replace(Path.DirectorySeparatorChar, '/');
        var symbols = await store.GetSymbolsInPathsAsync(repository.Id, [normalizedPath], cancellationToken);
        var related = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in symbols)
            foreach (var relation in await store.GetRelationsAsync(repository.Id, symbol.QualifiedName, limit * 4, cancellationToken))
            {
                if (!string.Equals(relation.SourcePath, normalizedPath, StringComparison.OrdinalIgnoreCase)) related.Add(relation.SourcePath);
                foreach (var target in await store.FindSymbolsAsync(repository.Id, relation.TargetName, 20, cancellationToken))
                    if (!string.Equals(target.Path, normalizedPath, StringComparison.OrdinalIgnoreCase)) related.Add(target.Path);
            }
        var result = related.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).Take(Math.Clamp(limit, 1, 100)).ToArray();
        await TraceAsync(repository.Id, "get_related_files", path, symbols.Count, result.Length, 0, clock.ElapsedMilliseconds, new { limit }, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<RelationshipRecord>> GetDependencyChainAsync(string? repositoryRoot, string symbol, int depth = 3, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, symbol, cancellationToken); var clock = Stopwatch.StartNew();
        var result = (await ExpandRelationsAsync(repository.Id, symbol, depth, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
        await TraceAsync(repository.Id, "get_dependency_chain", symbol, result.Length, result.Length, 0, clock.ElapsedMilliseconds, new { depth }, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<string>> GetChangeImpactAsync(string? repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, string.Join(' ', paths), cancellationToken); var clock = Stopwatch.StartNew();
        var normalizedPaths = paths.Take(50).Select(path => path.Replace(Path.DirectorySeparatorChar, '/')).ToArray();
        var changedSymbols = await store.GetSymbolsInPathsAsync(repository.Id, normalizedPaths, cancellationToken);
        var impacted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in changedSymbols)
            foreach (var relation in await store.GetRelationsAsync(repository.Id, symbol.QualifiedName, 200, cancellationToken))
            {
                impacted.Add(relation.SourcePath);
                if (IsXamlRelationship(relation.Kind))
                    foreach (var target in await store.FindSymbolsAsync(repository.Id, relation.TargetName, 20, cancellationToken)) impacted.Add(target.Path);
            }
        foreach (var path in normalizedPaths) impacted.Remove(path);
        var result = impacted.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        await TraceAsync(repository.Id, "get_change_impact", string.Join(',', normalizedPaths), changedSymbols.Count, result.Length, 0, clock.ElapsedMilliseconds, new { paths = normalizedPaths }, cancellationToken);
        return result;
    }

    public async Task<ContextResult> BuildContextAsync(string? repositoryRoot, string task, int tokenBudget = 6000, string? sessionId = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(task)) throw new ArgumentException("Task is required.", nameof(task));
        tokenBudget = Math.Clamp(tokenBudget, 256, 24_000);
        var repository = await RequireRepositoryAsync(repositoryRoot, task, cancellationToken); var clock = Stopwatch.StartNew();
        var candidates = new List<CodeSearchResult>();
        foreach (var path in ExtractSourcePathCandidates(task))
        {
            if (!string.IsNullOrWhiteSpace(await store.GetFileContentAsync(repository.Id, path, cancellationToken)))
                candidates.Add(new CodeSearchResult(path, string.Empty, double.MaxValue, DateTimeOffset.UtcNow));
        }
        candidates.AddRange(await HybridSearchAsync(repository.Id, task, 24, cancellationToken));
        candidates = candidates
            .GroupBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(candidate => candidate.Score).First())
            .OrderByDescending(candidate => candidate.Score)
            .ToList();
        if (candidates.Count == 0)
        {
            // A task commonly combines a precise identifier/path with words that do not occur in source. FTS uses
            // AND semantics, so retry individual meaningful terms to build useful context rather than returning none.
            var fallbackCandidates = new List<CodeSearchResult>();
            foreach (var term in ExtractRepositorySelectionTerms(task))
                fallbackCandidates.AddRange(await HybridSearchAsync(repository.Id, term, 6, cancellationToken));
            candidates = fallbackCandidates
                .GroupBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(candidate => candidate.Score).First())
                .OrderByDescending(candidate => candidate.Score)
                .Take(24)
                .ToList();
        }
        var selected = new List<ContextSnippet>(); var used = 0;
        foreach (var candidate in candidates.OrderByDescending(x => x.Score))
        {
            var content = await store.GetFileContentAsync(repository.Id, candidate.Path, cancellationToken);
            if (string.IsNullOrWhiteSpace(content)) continue;
            var maxChars = Math.Min(content.Length, Math.Max(600, (tokenBudget - used) * 4));
            var clipped = ClipAroundTask(content, task, maxChars);
            var tokens = EstimateTokens(clipped);
            if (used + tokens > tokenBudget && selected.Count > 0) continue;
            selected.Add(new ContextSnippet(candidate.Path, clipped, candidate.Score, tokens)); used += tokens;
            if (used >= tokenBudget) break;
        }
        var traceId = Guid.NewGuid().ToString("N");
        var summary = $"Selected {selected.Count} focused snippets from {repository.Name}; estimated context size {used}/{tokenBudget} tokens.";
        await TraceAsync(repository.Id, "build_context", task, candidates.Count, selected.Count, used, clock.ElapsedMilliseconds, new { tokenBudget, selected = selected.Select(x => x.Path).ToArray() }, cancellationToken, traceId);
        if (!string.IsNullOrWhiteSpace(sessionId)) await store.UpsertSessionAsync(new SessionRecord(sessionId, repository.Id, task, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(4), string.Join(',', selected.Select(x => x.Path))), cancellationToken);
        return new ContextResult(repository.RootPath, task, tokenBudget, used, selected, summary, traceId);
    }

    public Task<DashboardSummary> GetSummaryAsync(CancellationToken cancellationToken = default) => store.GetSummaryAsync(cancellationToken);
    public async Task<VisualizationData> GetVisualizationDataAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, "dashboard visualization", cancellationToken);
        var files = await store.GetFileStructureMetricsAsync(repository.Id, cancellationToken);
        var resolved = await store.GetResolvedFileDependenciesAsync(repository.Id, cancellationToken);
        var modules = resolved
            .Select(edge => new { Source = ModuleForPath(edge.SourcePath), Target = ModuleForPath(edge.TargetPath), edge.Kind, edge.RelationshipCount })
            .GroupBy(edge => (edge.Source, edge.Target, edge.Kind), ModulePairComparer.OrdinalIgnoreCase)
            .Select(group => new ModuleDependencyMetric(group.Key.Source, group.Key.Target, group.Key.Kind, group.Sum(item => item.RelationshipCount)))
            .OrderByDescending(item => item.RelationshipCount)
            .Take(500)
            .ToArray();
        return new VisualizationData(files, modules);
    }
    public Task<IReadOnlyList<IndexJobRecord>> GetJobsAsync(long? repositoryId = null, CancellationToken cancellationToken = default) => store.GetJobsAsync(repositoryId, cancellationToken);
    public Task<IReadOnlyList<QueryTraceRecord>> GetQueryTracesAsync(int limit = 50, CancellationToken cancellationToken = default) => store.GetTracesAsync(limit, cancellationToken);
    public Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(CancellationToken cancellationToken = default) => store.GetSessionsAsync(cancellationToken);
    public Task<bool> ClearSessionAsync(string sessionId, CancellationToken cancellationToken = default) => store.ClearSessionAsync(sessionId, cancellationToken);

    public async Task<GraphResult> GetGraphAsync(string repositoryRoot, string symbol, int depth = 2, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, symbol, cancellationToken);
        var edges = (await ExpandRelationsAsync(repository.Id, symbol, depth, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
        // Keep the requested symbol visible even when it has no indexed relationships yet.
        var names = edges.SelectMany(edge => new[] { edge.SourceQualifiedName, edge.TargetName })
            .Append(symbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();
        var nodes = new List<SymbolRecord>();
        foreach (var name in names)
            nodes.AddRange((await store.FindSymbolsAsync(repository.Id, name, 5, cancellationToken))
                .Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.QualifiedName, name, StringComparison.OrdinalIgnoreCase))
                .Select(item => WithRepository(item, repository)));
        return new GraphResult(nodes.DistinctBy(node => node.Id).ToArray(), edges);
    }

    private async Task<RepositoryRecord> RequireRepositoryAsync(string? root, string selectionHint, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(root)) return await store.GetRepositoryByRootAsync(root, cancellationToken)
            ?? throw new InvalidOperationException($"Repository is not registered: {Path.GetFullPath(root)}. Register and index it first.");
        var repositories = await store.GetRepositoriesAsync(cancellationToken);
        return repositories.Count switch
        {
            1 => repositories[0],
            0 => throw new InvalidOperationException("No repository is registered. Register and index a repository in the dashboard first."),
            _ => SelectCandidate(await ScoreRepositoriesAsync(selectionHint, cancellationToken))?.Repository
                ?? throw new InvalidOperationException("More than one repository is registered and no unambiguous match was found. Mention the repository name or a more specific symbol in the request.")
        };
    }

    private async Task<IReadOnlyList<ScoredRepository>> ScoreRepositoriesAsync(string query, CancellationToken cancellationToken)
    {
        var repositories = await store.GetRepositoriesAsync(cancellationToken);
        var identifierTerms = ExtractRepositorySelectionTerms(query);
        var scored = new List<ScoredRepository>();
        foreach (var repository in repositories)
        {
            var score = 0;
            var reasons = new List<string>();
            var searchTerms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var repositoryTerms = (repository.Name + " " + Path.GetFileName(repository.RootPath)).Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var nameMatches = repositoryTerms.Count(term => term.Length > 2 && searchTerms.Any(value => value.Contains(term, StringComparison.OrdinalIgnoreCase)));
            if (nameMatches > 0) { score += nameMatches * 30; reasons.Add("repository name matches request"); }

            var symbols = await store.FindSymbolsAsync(repository.Id, query, 5, cancellationToken);
            if (symbols.Count > 0)
            {
                var exact = symbols.Any(symbol => string.Equals(symbol.Name, query, StringComparison.OrdinalIgnoreCase) || string.Equals(symbol.QualifiedName, query, StringComparison.OrdinalIgnoreCase));
                score += exact ? 1_000 : 100;
                reasons.Add(exact ? "exact indexed symbol match" : "indexed symbol match");
            }

            try
            {
                var code = await store.SearchAsync(repository.Id, query, 3, cancellationToken);
                if (code.Count > 0) { score += Math.Min(60, code.Count * 20); reasons.Add("full-text code match"); }
            }
            catch (ArgumentException) { /* A path or punctuation-only hint can still be resolved by symbols/name. */ }

            // Natural-language requests usually contain a source path plus prose. An FTS query requires every
            // word, so "Read Models/Customer.cs and extract properties" can have no exact FTS hit even though
            // Customer is unique to one repository. Add bounded evidence from meaningful identifiers instead.
            foreach (var term in identifierTerms)
            {
                try
                {
                    if ((await store.SearchAsync(repository.Id, term, 1, cancellationToken)).Count > 0)
                    {
                        score += 20;
                        reasons.Add($"indexed identifier '{term}'");
                    }
                }
                catch (ArgumentException) { /* Ignore malformed individual terms. */ }
            }

            if (score > 0) scored.Add(new ScoredRepository(repository, score, string.Join(", ", reasons)));
        }
        return scored.OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Repository.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ScoredRepository? SelectCandidate(IReadOnlyList<ScoredRepository> candidates)
    {
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];
        // Equal/near-equal evidence is not safe enough to silently search the wrong repository.
        return candidates[0].Score >= candidates[1].Score + 25 ? candidates[0] : null;
    }

    private static readonly HashSet<string> RepositorySelectionNoiseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "are", "class", "code", "definition", "definitions", "extract", "file", "for", "from",
        "get", "inspect", "model", "models", "properties", "property", "read", "source", "the", "with"
    };

    private static string[] ExtractRepositorySelectionTerms(string value) => Regex.Matches(value, "[\\p{L}_][\\p{L}\\p{N}_]{2,}")
        .Select(match => match.Value)
        .Where(term => !RepositorySelectionNoiseWords.Contains(term))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(6)
        .ToArray();

    private static string[] ExtractSourcePathCandidates(string value) => Regex.Matches(value, "(?:[\\p{L}\\p{N}_.-]+[/\\\\])+[\\p{L}\\p{N}_.-]+\\.(?:cs|xaml)", RegexOptions.IgnoreCase)
        .Select(match => match.Value.Trim().Trim('/', '\\').Replace('\\', '/'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(4)
        .ToArray();

    private async Task<IReadOnlyList<RelationshipRecord>> ExpandRelationsAsync(long repositoryId, string seed, int depth, CancellationToken cancellationToken)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { seed };
        var all = new List<RelationshipRecord>(); var frontier = new[] { seed };
        for (var level = 0; level < Math.Clamp(depth, 1, 6) && frontier.Length > 0; level++)
        {
            var next = new List<string>();
            foreach (var item in frontier)
                foreach (var relation in await store.GetRelationsAsync(repositoryId, item, 100, cancellationToken))
                    if (all.All(existing => existing.Id != relation.Id))
                    {
                        all.Add(relation);
                        if (visited.Add(relation.TargetName)) next.Add(relation.TargetName);
                    }
            frontier = next.Take(100).ToArray();
        }
        return all;
    }

    private async Task IndexEmbeddingAsync(long repositoryId, SourceDocument source, CancellationToken cancellationToken)
    {
        if (!embeddings.IsEnabled) return;

        var maximumCharacters = Math.Max(256, _options.EmbeddingMaximumCharacters);
        var content = source.Content.Length <= maximumCharacters ? source.Content : source.Content[..maximumCharacters];
        // Keep the path with the source so queries such as "checkout handler" can match both file intent and code.
        var input = $"Path: {source.RelativePath}\n\n{content}";
        try
        {
            var vector = await embeddings.CreateEmbeddingAsync(input, cancellationToken);
            if (vector is { Length: > 0 })
                await store.UpsertEmbeddingAsync(repositoryId, source.RelativePath, embeddings.Model, vector, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // Embeddings enrich the index but must not prevent the FTS/symbol index from being usable offline.
            logger.LogWarning(exception, "Unable to embed {Path}; keyword retrieval remains available.", source.RelativePath);
        }
    }

    private async Task<IReadOnlyList<CodeSearchResult>> HybridSearchAsync(long repositoryId, string query, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("A search query is required.", nameof(query));
        limit = Math.Clamp(limit, 1, 100);

        IReadOnlyList<CodeSearchResult> fullText = [];
        try
        {
            fullText = await store.SearchAsync(repositoryId, query, Math.Max(limit, 24), cancellationToken);
        }
        catch (ArgumentException)
        {
            // FTS5 deliberately rejects punctuation-only queries; an embedding can still be useful for prose.
        }

        IReadOnlyList<CodeSearchResult> semantic = [];
        if (embeddings.IsEnabled)
            try
            {
                var queryVector = await embeddings.CreateEmbeddingAsync(query, cancellationToken);
                if (queryVector is { Length: > 0 })
                    semantic = await store.SearchSemanticAsync(repositoryId, embeddings.Model, queryVector, Math.Max(limit, 24), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Semantic search unavailable; using FTS5 results only.");
            }

        return MergeHybridResults(fullText, semantic, limit);
    }

    private static IReadOnlyList<CodeSearchResult> MergeHybridResults(
        IReadOnlyList<CodeSearchResult> fullText,
        IReadOnlyList<CodeSearchResult> semantic,
        int limit)
    {
        // Reciprocal-rank fusion avoids comparing FTS BM25 and cosine values directly while favouring files
        // supported by both retrieval methods. Keyword matches receive a small tie-breaking preference.
        var merged = new Dictionary<string, (CodeSearchResult Result, double Score)>(StringComparer.OrdinalIgnoreCase);
        Add(fullText, 1.0);
        Add(semantic, 0.9);
        return merged.Values
            .OrderByDescending(value => value.Score)
            .ThenBy(value => value.Result.Path, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(value => value.Result with { Score = value.Score })
            .ToArray();

        void Add(IReadOnlyList<CodeSearchResult> results, double weight)
        {
            for (var index = 0; index < results.Count; index++)
            {
                var item = results[index];
                var contribution = weight / (60 + index + 1);
                if (merged.TryGetValue(item.Path, out var existing))
                {
                    var preferred = string.IsNullOrWhiteSpace(existing.Result.Snippet) && !string.IsNullOrWhiteSpace(item.Snippet)
                        ? item
                        : existing.Result;
                    merged[item.Path] = (preferred, existing.Score + contribution);
                }
                else merged[item.Path] = (item, contribution);
            }
        }
    }

    private async Task TraceAsync(long repositoryId, string tool, string query, int candidates, int selected, int tokens, long elapsed, object details, CancellationToken ct, string? id = null) =>
        await store.TraceAsync(new QueryTraceRecord(id ?? Guid.NewGuid().ToString("N"), repositoryId, tool, query, DateTimeOffset.UtcNow, candidates, selected, tokens, elapsed, JsonSerializer.Serialize(details)), ct);

    private async Task<IReadOnlyList<SourceDocument>> ReadSourceFilesAsync(string root, CancellationToken cancellationToken)
    {
        var result = new List<SourceDocument>();
        foreach (var path in EnumerateSourceFiles(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (info.Length > _options.MaximumFileBytes)
                {
                    logger.LogDebug("Skipping {Path}: file exceeds configured maximum size.", path);
                    continue;
                }
                var content = await File.ReadAllTextAsync(path, cancellationToken);
                result.Add(new SourceDocument(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), content, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))), info.LastWriteTimeUtc));
            }
            catch (IOException exception) { logger.LogWarning(exception, "Skipping unreadable source file {Path}.", path); }
            catch (UnauthorizedAccessException exception) { logger.LogWarning(exception, "Skipping inaccessible source file {Path}.", path); }
        }
        return result;
    }

    private IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var rules = new RepositoryIgnoreRules(root, _options.ExcludedDirectories);
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> children;
            try { children = Directory.EnumerateFileSystemEntries(directory); }
            catch (IOException exception) { logger.LogWarning(exception, "Skipping unreadable directory {Directory}.", directory); continue; }
            catch (UnauthorizedAccessException exception) { logger.LogWarning(exception, "Skipping inaccessible directory {Directory}.", directory); continue; }
            foreach (var child in children)
            {
                if (IsReparsePoint(child)) continue;
                if (Directory.Exists(child))
                {
                    if (!rules.IsIgnored(child, isDirectory: true)) pending.Push(child);
                }
                else if ((child.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(child).Equals(".cs", StringComparison.OrdinalIgnoreCase))
                    && !child.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                    && !rules.IsIgnored(child, isDirectory: false)) yield return child;
            }
        }
    }

    private async Task<Dictionary<string, List<SemanticModel>>> CreateSemanticModelsAsync(string root, IReadOnlyList<SourceDocument> sources, ProjectMetadata projectMetadata, CancellationToken cancellationToken)
    {
        var fallback = CreateFallbackSemanticModels(sources);
        var workspaceModels = await TryCreateWorkspaceSemanticModelsAsync(root, sources, projectMetadata, cancellationToken);
        if (workspaceModels.Count == 0) return fallback;

        foreach (var (path, models) in workspaceModels) fallback[path] = models;
        logger.LogInformation("Using MSBuildWorkspace semantic analysis for {Count} C# files in {Repository}.", workspaceModels.Count, root);
        return fallback;
    }

    private static Dictionary<string, List<SemanticModel>> CreateFallbackSemanticModels(IReadOnlyList<SourceDocument> sources)
    {
        var trees = sources.Where(IsCSharpSource).Select(source => CSharpSyntaxTree.ParseText(source.Content, path: source.RelativePath)).ToArray();
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator) ?? [];
        var references = trustedAssemblies.Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("CodeContextIndex", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.SyntaxTrees.ToDictionary(tree => tree.FilePath, tree => new List<SemanticModel> { compilation.GetSemanticModel(tree) }, StringComparer.Ordinal);
    }

    private async Task<Dictionary<string, List<SemanticModel>>> TryCreateWorkspaceSemanticModelsAsync(string root, IReadOnlyList<SourceDocument> sources, ProjectMetadata projectMetadata, CancellationToken cancellationToken)
    {
        if (projectMetadata.ProjectFiles.Count == 0) return new Dictionary<string, List<SemanticModel>>(StringComparer.Ordinal);

        try
        {
            EnsureMsBuildRegistered();
            using var workspace = MSBuildWorkspace.Create();
            var workspaceFailures = new List<string>();
            workspace.RegisterWorkspaceFailedHandler(eventArgs =>
            {
                logger.LogWarning("MSBuildWorkspace: {Diagnostic}", eventArgs.Diagnostic.Message);
                if (eventArgs.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure) workspaceFailures.Add(eventArgs.Diagnostic.Message);
            });

            var solution = projectMetadata.ProjectFiles.Where(path => path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (solution is not null)
                await workspace.OpenSolutionAsync(solution, cancellationToken: cancellationToken);
            foreach (var project in projectMetadata.ProjectFiles.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                if (!workspace.CurrentSolution.Projects.Any(loaded => string.Equals(loaded.FilePath, project, StringComparison.OrdinalIgnoreCase)))
                    await workspace.OpenProjectAsync(project, cancellationToken: cancellationToken);
            if (workspaceFailures.Count > 0)
            {
                logger.LogWarning("MSBuildWorkspace reported {Count} failures for {Repository}; using source-only semantic analysis.", workspaceFailures.Count, root);
                return new Dictionary<string, List<SemanticModel>>(StringComparer.Ordinal);
            }

            var sourcePaths = sources.Where(IsCSharpSource)
                .ToDictionary(source => Path.GetFullPath(Path.Combine(root, source.RelativePath)), source => source.RelativePath, StringComparer.OrdinalIgnoreCase);
            var models = new Dictionary<string, List<SemanticModel>>(StringComparer.Ordinal);
            foreach (var document in workspace.CurrentSolution.Projects.SelectMany(project => project.Documents).Where(document => document.FilePath is not null))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!sourcePaths.TryGetValue(Path.GetFullPath(document.FilePath!), out var relativePath)) continue;
                var model = await document.GetSemanticModelAsync(cancellationToken);
                if (model is null) continue;
                if (!models.TryGetValue(relativePath, out var existing))
                {
                    existing = [];
                    models.Add(relativePath, existing);
                }
                existing.Add(model);
            }
            return models;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "MSBuildWorkspace could not load {Repository}; using source-only semantic analysis.", root);
            return new Dictionary<string, List<SemanticModel>>(StringComparer.Ordinal);
        }
    }

    private async Task<ProjectMetadata> ReadProjectMetadataAsync(string root, CancellationToken cancellationToken)
    {
        var files = EnumerateProjectFiles(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return new ProjectMetadata([], null);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var relativePath = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                hash.AppendData(Encoding.UTF8.GetBytes(relativePath));
                hash.AppendData([0]);
                hash.AppendData(await File.ReadAllBytesAsync(file, cancellationToken));
                hash.AppendData([0]);
            }
            catch (IOException exception) { logger.LogWarning(exception, "Unable to fingerprint project metadata {Path}; semantic analysis will refresh.", file); return new ProjectMetadata(files.Where(IsWorkspaceProjectFile).ToArray(), Guid.NewGuid().ToString("N")); }
            catch (UnauthorizedAccessException exception) { logger.LogWarning(exception, "Unable to fingerprint project metadata {Path}; semantic analysis will refresh.", file); return new ProjectMetadata(files.Where(IsWorkspaceProjectFile).ToArray(), Guid.NewGuid().ToString("N")); }
        }
        return new ProjectMetadata(files.Where(IsWorkspaceProjectFile).ToArray(), Convert.ToHexString(hash.GetHashAndReset()));
    }

    private IEnumerable<string> EnumerateProjectFiles(string root)
    {
        var rules = new RepositoryIgnoreRules(root, _options.ExcludedDirectories);
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> children;
            try { children = Directory.EnumerateFileSystemEntries(directory); }
            catch (IOException exception) { logger.LogWarning(exception, "Skipping unreadable directory {Directory}.", directory); continue; }
            catch (UnauthorizedAccessException exception) { logger.LogWarning(exception, "Skipping inaccessible directory {Directory}.", directory); continue; }
            foreach (var child in children)
            {
                if (IsReparsePoint(child)) continue;
                if (Directory.Exists(child))
                {
                    if (!rules.IsIgnored(child, isDirectory: true)) pending.Push(child);
                }
                else if (IsProjectMetadataFile(child)
                    && !rules.IsIgnored(child, isDirectory: false)) yield return child;
            }
        }
    }

    private static void EnsureMsBuildRegistered()
    {
        lock (MsBuildRegistrationLock)
            if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
    }

    private static IReadOnlyList<IndexedSymbol> ExtractSymbols(IReadOnlyList<SemanticModel> models, XamlDocument? pairedXaml) => models.SelectMany(model => ExtractSymbolsForModel(model, pairedXaml))
        .GroupBy(symbol => $"{symbol.Kind}\u001F{symbol.QualifiedName}", StringComparer.Ordinal)
        .Select(group =>
        {
            var first = group.First();
            var relationships = group.SelectMany(symbol => symbol.Relationships)
                .GroupBy(relation => $"{relation.Kind}\u001F{relation.TargetName}", StringComparer.OrdinalIgnoreCase)
                .Select(relation => relation.First()).ToArray();
            return first with { Relationships = relationships };
        }).ToArray();

    private static IReadOnlyList<IndexedSymbol> ExtractSymbolsForModel(SemanticModel model, XamlDocument? pairedXaml)
    {
        var tree = model.SyntaxTree;
        var root = tree.GetRoot(); var symbols = new List<IndexedSymbol>();
        foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol typeSymbol) continue;
            var qualified = Display(typeSymbol);
            var relations = new List<IndexedRelation>();
            if (typeSymbol.BaseType is { SpecialType: not SpecialType.System_Object } baseType) relations.Add(new IndexedRelation(Display(baseType), "inherits"));
            foreach (var implemented in typeSymbol.Interfaces) relations.Add(new IndexedRelation(Display(implemented), typeSymbol.TypeKind == TypeKind.Interface ? "inherits" : "implements"));
            if (pairedXaml?.ClassName is not null && string.Equals(Display(typeSymbol), pairedXaml.ClassName, StringComparison.Ordinal))
                relations.Add(new IndexedRelation(pairedXaml.ViewQualifiedName, "code-behind-for"));
            symbols.Add(new IndexedSymbol(typeSymbol.Name, qualified, typeSymbol.TypeKind.ToString(), GetLine(tree, declaration), typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), relations));
        }
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(method) is not IMethodSymbol methodSymbol) continue;
            var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
                .Where(called => called is not null)
                .Select(called => new IndexedRelation(Display(called!.OriginalDefinition), "calls"))
                .DistinctBy(relation => relation.TargetName, StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
            symbols.Add(new IndexedSymbol(methodSymbol.Name, Display(methodSymbol), "Method", GetLine(tree, method), methodSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), calls));
        }
        foreach (var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(property) is not IPropertySymbol propertySymbol) continue;
            symbols.Add(new IndexedSymbol(propertySymbol.Name, Display(propertySymbol), "Property", GetLine(tree, property), propertySymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), []));
        }
        return symbols;
    }

    private XamlDocument ParseXamlDocument(SourceDocument source)
    {
        var codeBehindPath = Path.ChangeExtension(source.RelativePath, ".xaml.cs").Replace(Path.DirectorySeparatorChar, '/');
        var fallbackName = Path.GetFileNameWithoutExtension(source.RelativePath);
        try
        {
            using var text = new StringReader(source.Content);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var document = XDocument.Load(reader, LoadOptions.SetLineInfo);
            var root = document.Root;
            var className = root?.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value.Trim();
            className = string.IsNullOrWhiteSpace(className) ? null : className;
            var viewName = className?.Split('.').Last() ?? fallbackName;
            return new XamlDocument(source.RelativePath, codeBehindPath, viewName, className, root, null);
        }
        catch (XmlException exception)
        {
            logger.LogWarning(exception, "Unable to parse XAML source {Path}; it will remain searchable as text.", source.RelativePath);
            return new XamlDocument(source.RelativePath, codeBehindPath, fallbackName, null, null, exception.Message);
        }
    }

    private static IReadOnlyList<IndexedSymbol> ExtractXamlSymbols(XamlDocument document)
    {
        if (document.Root is null) return [];
        var symbols = new List<IndexedSymbol>();
        var rootLine = GetLine(document.Root);
        var rootRelations = new List<IndexedRelation>();
        if (document.ClassName is not null) rootRelations.Add(new IndexedRelation(document.ClassName, "code-behind"));
        symbols.Add(new IndexedSymbol(document.ViewName, document.ViewQualifiedName, "XamlView", rootLine, document.Root.Name.LocalName, rootRelations));

        foreach (var element in document.Root.DescendantsAndSelf())
        {
            var name = GetXamlName(element);
            var relations = ExtractXamlRelations(element, document.ClassName);
            if (name is null)
            {
                if (relations.Count == 0) continue;
                name = element.Name.LocalName;
            }
            var qualified = $"XamlElement:{document.RelativePath}#{name}";
            relations.Insert(0, new IndexedRelation(document.ViewQualifiedName, "part-of-view"));
            symbols.Add(new IndexedSymbol(name, qualified, "XamlElement", GetLine(element), element.Name.LocalName, relations));
        }
        return symbols;
    }

    private static List<IndexedRelation> ExtractXamlRelations(XElement element, string? className)
    {
        var relations = new List<IndexedRelation>();
        foreach (var attribute in element.Attributes())
        {
            var value = attribute.Value.Trim();
            if (IsEventAttribute(attribute.Name.LocalName) && IsIdentifier(value) && className is not null)
                relations.Add(new IndexedRelation($"{className}.{value}", "event-handler"));
            else if (TryGetBindingPath(value, out var bindingPath))
                relations.Add(new IndexedRelation($"Binding:{bindingPath}", "binding"));
        }
        return relations.GroupBy(relation => $"{relation.Kind}\u001F{relation.TargetName}", StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
    }

    private static bool IsCSharpSource(SourceDocument source) => source.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    private static bool IsXamlSource(SourceDocument source) => source.RelativePath.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);
    private static bool IsXamlCodeBehind(SourceDocument source) => source.RelativePath.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase);
    private static bool IsWorkspaceProjectFile(string path) => path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
    private static bool IsProjectMetadataFile(string path)
    {
        var name = Path.GetFileName(path);
        return IsWorkspaceProjectFile(path)
            || path.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NuGet.config", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Directory.Packages.", StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsXamlRelationship(string kind) => kind is "code-behind" or "code-behind-for" or "event-handler" or "part-of-view";
    private static string ModuleForPath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return "(root)";
        if (segments.Length == 1 || Path.HasExtension(segments[1])) return segments[0];
        return $"{segments[0]}/{segments[1]}";
    }
    private sealed class ModulePairComparer : IEqualityComparer<(string Source, string Target, string Kind)>
    {
        public static readonly ModulePairComparer OrdinalIgnoreCase = new();
        public bool Equals((string Source, string Target, string Kind) x, (string Source, string Target, string Kind) y) => string.Equals(x.Source, y.Source, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Target, y.Target, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Kind, y.Kind, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Source, string Target, string Kind) value) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Source), StringComparer.OrdinalIgnoreCase.GetHashCode(value.Target), StringComparer.OrdinalIgnoreCase.GetHashCode(value.Kind));
    }
    private static string? GetXamlName(XElement element) => element.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value
        ?? element.Attribute("Name")?.Value;
    private static bool IsEventAttribute(string name) => name is "Click" or "Loaded" or "Unloaded" or "Initialized" or "Closing" or "Closed" or "Activated" or "Deactivated"
        or "MouseDown" or "MouseUp" or "MouseMove" or "MouseEnter" or "MouseLeave" or "MouseWheel" or "KeyDown" or "KeyUp" or "TextInput"
        or "Drop" or "DragEnter" or "DragLeave" or "DragOver" or "Checked" or "Unchecked" or "Indeterminate" or "GotFocus" or "LostFocus"
        || name.EndsWith("Changed", StringComparison.Ordinal) || name.EndsWith("Click", StringComparison.Ordinal) || name.EndsWith("Selected", StringComparison.Ordinal);
    private static bool IsIdentifier(string value) => value.Length > 0 && SyntaxFacts.IsIdentifierStartCharacter(value[0]) && value.All(SyntaxFacts.IsIdentifierPartCharacter);
    private static bool TryGetBindingPath(string value, out string path)
    {
        path = string.Empty;
        if (!value.StartsWith("{Binding", StringComparison.OrdinalIgnoreCase)) return false;
        var body = value[8..].Trim().TrimEnd('}').Trim();
        var explicitPath = Regex.Match(body, @"(?:^|,)\s*Path\s*=\s*(?<path>[^,\s}]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        path = explicitPath.Success
            ? explicitPath.Groups["path"].Value
            : body.Split([',', ' ', '}'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        if (path.Contains('=', StringComparison.Ordinal) || path.StartsWith('{')) path = string.Empty;
        return path.Length > 0;
    }

    private static string Display(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    private static CodeSearchResult WithRepository(CodeSearchResult result, RepositoryRecord repository) => result with { RepositoryName = repository.Name, RepositoryRoot = repository.RootPath, AbsolutePath = Path.Combine(repository.RootPath, result.Path) };
    private static SymbolRecord WithRepository(SymbolRecord result, RepositoryRecord repository) => result with { RepositoryName = repository.Name, RepositoryRoot = repository.RootPath, AbsolutePath = Path.Combine(repository.RootPath, result.Path) };
    private static RelationshipRecord WithRepository(RelationshipRecord result, RepositoryRecord repository) => result with { RepositoryName = repository.Name, RepositoryRoot = repository.RootPath, SourceAbsolutePath = Path.Combine(repository.RootPath, result.SourcePath) };
    private static bool IsReparsePoint(string path) { try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch (IOException) { return true; } catch (UnauthorizedAccessException) { return true; } }
    private static int GetLine(SyntaxTree tree, SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
    private static int GetLine(XElement element) => element is IXmlLineInfo lineInfo && lineInfo.HasLineInfo() ? lineInfo.LineNumber : 1;
    private static int EstimateTokens(string content) => Math.Max(1, (int)Math.Ceiling(content.Length / 4d));
    private static string ClipAroundTask(string content, string task, int maximumChars)
    {
        if (content.Length <= maximumChars) return content;
        var term = task.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).OrderByDescending(value => value.Length).FirstOrDefault() ?? string.Empty;
        var match = content.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (match < 0) return content[..maximumChars];
        var start = Math.Max(0, match - maximumChars / 3);
        start = Math.Min(start, content.Length - maximumChars);
        var prefix = start > 0 ? "// … context clipped …\n" : string.Empty;
        var suffix = start + maximumChars < content.Length ? "\n// … context clipped …" : string.Empty;
        return prefix + content.Substring(start, maximumChars) + suffix;
    }

    private sealed record SourceDocument(string RelativePath, string Content, string Hash, DateTimeOffset LastWriteUtc);
    private sealed record ProjectMetadata(IReadOnlyList<string> ProjectFiles, string? Hash);
    private sealed record XamlDocument(string RelativePath, string CodeBehindPath, string ViewName, string? ClassName, XElement? Root, string? ParseError)
    {
        public string ViewQualifiedName => $"XamlView:{RelativePath}";
    }
    private sealed record ScoredRepository(RepositoryRecord Repository, int Score, string Reason);
}

public sealed class IndexingFailedException(IndexJobRecord job, RepositoryRecord repository, Exception innerException) : Exception($"Indexing failed for {repository.RootPath} (job {job.Id}).", innerException)
{
    public IndexJobRecord Job { get; } = job;
    public RepositoryRecord Repository { get; } = repository;
}
