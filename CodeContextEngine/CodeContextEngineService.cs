using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Options;

namespace CodeContextEngine;

/// <summary>Indexes C# into a persistent symbol graph and assembles bounded, task-focused context.</summary>
public sealed class CodeContextEngineService(SqliteIndexStore store, IOptions<EngineOptions> options, ILogger<CodeContextEngineService> logger) : ICodeContextEngine
{
    private readonly EngineOptions _options = options.Value;
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    public async Task<RepositoryRecord> RegisterRepositoryAsync(RepositoryRegistration registration, CancellationToken cancellationToken = default) =>
        await store.GetOrAddRepositoryAsync(registration.RootPath, registration.Name, cancellationToken);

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
        var scanned = 0;
        var changed = 0;
        var deleted = 0;
        try
        {
            var repository = await store.GetRepositoryAsync(repositoryId, cancellationToken)
                ?? throw new KeyNotFoundException($"Repository {repositoryId} is not registered.");
            job = await store.CreateJobAsync(repositoryId, cancellationToken);

            var sources = await ReadSourceFilesAsync(repository.RootPath, cancellationToken);
            scanned = sources.Count;
            var compilation = CreateCompilation(sources);
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = await store.GetFileAsync(repositoryId, source.RelativePath, cancellationToken);
                if (existing?.Hash == source.Hash) continue;

                var treeForModel = compilation.SyntaxTrees.First(candidate => string.Equals(candidate.FilePath, source.RelativePath, StringComparison.Ordinal));
                var symbols = ExtractSymbols(treeForModel, compilation.GetSemanticModel(treeForModel));
                await store.UpsertFileAsync(repositoryId, new IndexedFile(source.RelativePath, source.Hash, source.LastWriteUtc, source.Content, symbols), cancellationToken);
                changed++;
            }

            // Only successfully readable, eligible sources are kept. This removes stale entries when a file is deleted,
            // ignored, unreadable, or grows beyond the configured safety limit.
            deleted = await store.DeleteMissingFilesAsync(repositoryId, sources.Select(source => source.RelativePath).ToHashSet(StringComparer.Ordinal), cancellationToken);
            var completed = await store.CompleteJobAsync(job, scanned, changed, deleted, null, cancellationToken);
            var refreshed = await store.GetRepositoryAsync(repositoryId, cancellationToken) ?? throw new InvalidOperationException("Repository disappeared after indexing.");
            logger.LogInformation("Indexed {Repository}: {Scanned} scanned, {Changed} changed, {Deleted} removed.", repository.Name, scanned, changed, deleted);
            return new IndexResult(completed, refreshed);
        }
        catch (Exception exception) when (job is not null)
        {
            var completed = await store.CompleteJobAsync(job, scanned, changed, deleted, exception, CancellationToken.None);
            var repository = await store.GetRepositoryAsync(job.RepositoryId, CancellationToken.None)
                ?? throw new InvalidOperationException("Repository disappeared while its failed job was recorded.", exception);
            throw new IndexingFailedException(completed, repository, exception);
        }
        finally { _indexLock.Release(); }
    }

    public async Task<IReadOnlyList<CodeSearchResult>> SearchCodeAsync(string? repositoryRoot, string query, int limit = 12, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, query, cancellationToken); var clock = Stopwatch.StartNew();
        var result = (await store.SearchAsync(repository.Id, query, limit, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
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
                impacted.Add(relation.SourcePath);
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
        var candidates = await store.SearchAsync(repository.Id, task, 24, cancellationToken); var selected = new List<ContextSnippet>(); var used = 0;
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
    public Task<IReadOnlyList<IndexJobRecord>> GetJobsAsync(long? repositoryId = null, CancellationToken cancellationToken = default) => store.GetJobsAsync(repositoryId, cancellationToken);
    public Task<IReadOnlyList<QueryTraceRecord>> GetQueryTracesAsync(int limit = 50, CancellationToken cancellationToken = default) => store.GetTracesAsync(limit, cancellationToken);
    public Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(CancellationToken cancellationToken = default) => store.GetSessionsAsync(cancellationToken);
    public Task<bool> ClearSessionAsync(string sessionId, CancellationToken cancellationToken = default) => store.ClearSessionAsync(sessionId, cancellationToken);

    public async Task<GraphResult> GetGraphAsync(string repositoryRoot, string symbol, int depth = 2, CancellationToken cancellationToken = default)
    {
        var repository = await RequireRepositoryAsync(repositoryRoot, symbol, cancellationToken);
        var edges = (await ExpandRelationsAsync(repository.Id, symbol, depth, cancellationToken)).Select(item => WithRepository(item, repository)).ToArray();
        var names = edges.SelectMany(edge => new[] { edge.SourceQualifiedName, edge.TargetName }).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
        var nodes = new List<SymbolRecord>();
        foreach (var name in names) nodes.AddRange((await store.FindSymbolsAsync(repository.Id, name, 5, cancellationToken)).Select(item => WithRepository(item, repository)));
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
                else if (Path.GetExtension(child).Equals(".cs", StringComparison.OrdinalIgnoreCase)
                    && !child.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                    && !rules.IsIgnored(child, isDirectory: false)) yield return child;
            }
        }
    }

    private static CSharpCompilation CreateCompilation(IReadOnlyList<SourceDocument> sources)
    {
        var trees = sources.Select(source => CSharpSyntaxTree.ParseText(source.Content, path: source.RelativePath)).ToArray();
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator) ?? [];
        var references = trustedAssemblies.Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("CodeContextIndex", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static IReadOnlyList<IndexedSymbol> ExtractSymbols(SyntaxTree tree, SemanticModel model)
    {
        var root = tree.GetRoot(); var symbols = new List<IndexedSymbol>();
        foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol typeSymbol) continue;
            var qualified = Display(typeSymbol);
            var relations = new List<IndexedRelation>();
            if (typeSymbol.BaseType is { SpecialType: not SpecialType.System_Object } baseType) relations.Add(new IndexedRelation(Display(baseType), "inherits"));
            foreach (var implemented in typeSymbol.Interfaces) relations.Add(new IndexedRelation(Display(implemented), typeSymbol.TypeKind == TypeKind.Interface ? "inherits" : "implements"));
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

    private static string Display(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    private static CodeSearchResult WithRepository(CodeSearchResult result, RepositoryRecord repository) => result with { RepositoryName = repository.Name, RepositoryRoot = repository.RootPath, AbsolutePath = Path.Combine(repository.RootPath, result.Path) };
    private static SymbolRecord WithRepository(SymbolRecord result, RepositoryRecord repository) => result with { RepositoryName = repository.Name, RepositoryRoot = repository.RootPath, AbsolutePath = Path.Combine(repository.RootPath, result.Path) };
    private static RelationshipRecord WithRepository(RelationshipRecord result, RepositoryRecord repository) => result with { RepositoryName = repository.Name, RepositoryRoot = repository.RootPath, SourceAbsolutePath = Path.Combine(repository.RootPath, result.SourcePath) };
    private static bool IsReparsePoint(string path) { try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch (IOException) { return true; } catch (UnauthorizedAccessException) { return true; } }
    private static int GetLine(SyntaxTree tree, SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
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
    private sealed record ScoredRepository(RepositoryRecord Repository, int Score, string Reason);
}

public sealed class IndexingFailedException(IndexJobRecord job, RepositoryRecord repository, Exception innerException) : Exception($"Indexing failed for {repository.RootPath} (job {job.Id}).", innerException)
{
    public IndexJobRecord Job { get; } = job;
    public RepositoryRecord Repository { get; } = repository;
}
