using System.Collections.Concurrent;

namespace CodeContextEngine;

/// <summary>Debounces source changes and refreshes registered repositories in the background.</summary>
public sealed class RepositoryWatchService(SqliteIndexStore store, ICodeContextEngine engine, ILogger<RepositoryWatchService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<long, DateTimeOffset> _pending = new();
    private readonly Dictionary<long, FileSystemWatcher> _watchers = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextRefresh = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTimeOffset.UtcNow >= nextRefresh)
            {
                await RefreshWatchersAsync(stoppingToken);
                nextRefresh = DateTimeOffset.UtcNow.AddSeconds(15);
            }

            foreach (var (repositoryId, changedAt) in _pending.ToArray())
            {
                if (DateTimeOffset.UtcNow - changedAt < TimeSpan.FromSeconds(1) || !_pending.TryRemove(repositoryId, out _)) continue;
                try
                {
                    await engine.IndexAsync(repositoryId, stoppingToken);
                    logger.LogInformation("Automatically re-indexed repository {RepositoryId} after a source change.", repositoryId);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { logger.LogError(exception, "Automatic re-index failed for repository {RepositoryId}.", repositoryId); }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
        }
    }

    public override void Dispose()
    {
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        base.Dispose();
    }

    private async Task RefreshWatchersAsync(CancellationToken cancellationToken)
    {
        var repositories = await store.GetRepositoriesAsync(cancellationToken);
        var ids = repositories.Select(repository => repository.Id).ToHashSet();
        foreach (var obsolete in _watchers.Keys.Where(id => !ids.Contains(id)).ToArray())
            if (_watchers.Remove(obsolete, out var watcher)) watcher.Dispose();

        foreach (var repository in repositories)
        {
            if (_watchers.ContainsKey(repository.Id) || !Directory.Exists(repository.RootPath)) continue;
            try
            {
                var id = repository.Id;
                var watcher = new FileSystemWatcher(repository.RootPath, "*.cs")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler schedule = (_, _) => _pending[id] = DateTimeOffset.UtcNow;
                RenamedEventHandler renamed = (_, _) => _pending[id] = DateTimeOffset.UtcNow;
                ErrorEventHandler error = (_, eventArgs) =>
                {
                    logger.LogWarning(eventArgs.GetException(), "Repository watcher overflow/error for {Repository}; scheduling a refresh.", repository.RootPath);
                    _pending[id] = DateTimeOffset.UtcNow;
                };
                watcher.Changed += schedule; watcher.Created += schedule; watcher.Deleted += schedule; watcher.Renamed += renamed; watcher.Error += error;
                _watchers.Add(id, watcher);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Unable to watch repository {Repository}.", repository.RootPath);
            }
        }
    }
}
