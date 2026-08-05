using System.Collections.Concurrent;

namespace CodeContextEngine;

/// <summary>Debounces source changes and refreshes registered repositories in the background.</summary>
public sealed class RepositoryWatchService(IIndexStore store, IIndexJobQueue queue, ILogger<RepositoryWatchService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<long, DateTimeOffset> _pending = new();
    private readonly Dictionary<long, IReadOnlyList<FileSystemWatcher>> _watchers = [];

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
                    await queue.EnqueueAsync(new IndexRequest(repositoryId, "file-watcher", DateTimeOffset.UtcNow), stoppingToken);
                    logger.LogInformation("Queued automatic re-index for repository {RepositoryId} after a source change.", repositoryId);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { logger.LogError(exception, "Automatic re-index failed for repository {RepositoryId}.", repositoryId); }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
        }
    }

    public override void Dispose()
    {
        foreach (var watcher in _watchers.Values.SelectMany(watchers => watchers)) watcher.Dispose();
        base.Dispose();
    }

    private async Task RefreshWatchersAsync(CancellationToken cancellationToken)
    {
        var repositories = await store.GetRepositoriesAsync(cancellationToken);
        var ids = repositories.Where(repository => repository.SourceMode == RepositorySourceMode.WorkingTree).Select(repository => repository.Id).ToHashSet();
        foreach (var obsolete in _watchers.Keys.Where(id => !ids.Contains(id)).ToArray())
            if (_watchers.Remove(obsolete, out var watchers)) foreach (var watcher in watchers) watcher.Dispose();

        foreach (var repository in repositories)
        {
            if (repository.SourceMode != RepositorySourceMode.WorkingTree || _watchers.ContainsKey(repository.Id) || !Directory.Exists(repository.RootPath)) continue;
            try
            {
                var id = repository.Id;
                FileSystemEventHandler schedule = (_, eventArgs) => ScheduleIfIndexInput(id, eventArgs.FullPath);
                RenamedEventHandler renamed = (_, eventArgs) => ScheduleIfIndexInput(id, eventArgs.FullPath, eventArgs.OldFullPath);
                ErrorEventHandler error = (_, eventArgs) =>
                {
                    logger.LogWarning(eventArgs.GetException(), "Repository watcher overflow/error for {Repository}; scheduling a refresh.", repository.RootPath);
                    _pending[id] = DateTimeOffset.UtcNow;
                };
                var watchers = new List<FileSystemWatcher>();
                try
                {
                    foreach (var filter in new[] { "*.cs", "*.xaml", "*.csproj", "*.sln", "*.props", "*.targets", "global.json", "NuGet.config", "Directory.Build.*", "Directory.Packages.*" })
                    {
                        var watcher = new FileSystemWatcher(repository.RootPath, filter)
                        {
                            IncludeSubdirectories = true,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName
                        };
                        watcher.Changed += schedule; watcher.Created += schedule; watcher.Deleted += schedule; watcher.Renamed += renamed; watcher.Error += error;
                        watcher.EnableRaisingEvents = true;
                        watchers.Add(watcher);
                    }
                    _watchers.Add(id, watchers);
                }
                catch
                {
                    foreach (var watcher in watchers) watcher.Dispose();
                    throw;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Unable to watch repository {Repository}.", repository.RootPath);
            }
        }
    }

    private void ScheduleIfIndexInput(long repositoryId, params string[] paths)
    {
        if (paths.Any(IsIndexInput))
            _pending[repositoryId] = DateTimeOffset.UtcNow;
    }

    private static bool IsIndexInput(string path)
    {
        var name = Path.GetFileName(path);
        return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NuGet.config", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Directory.Packages.", StringComparison.OrdinalIgnoreCase);
    }
}
