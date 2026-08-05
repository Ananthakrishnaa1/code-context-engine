using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Threading.Channels;

namespace CodeContextEngine;

/// <summary>Provides the registered local directory as the current source snapshot.</summary>
public sealed class LocalFolderSourceSnapshotProvider : ISourceSnapshotProvider
{
    public Task<SourceSnapshot> GetSnapshotAsync(RepositoryRecord repository, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(repository.RootPath)) throw new DirectoryNotFoundException($"Repository source is unavailable: {repository.RootPath}");
        return Task.FromResult(new SourceSnapshot(repository.RootPath));
    }

    public ValueTask ReleaseSnapshotAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

/// <summary>Creates a temporary archive of an exact commit from a local Git repository without reading uncommitted working-tree changes.</summary>
public sealed class LocalGitCommitSourceSnapshotProvider : ISourceSnapshotProvider
{
    public async Task<SourceSnapshot> GetSnapshotAsync(RepositoryRecord repository, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(repository.RootPath)) throw new DirectoryNotFoundException($"Repository source is unavailable: {repository.RootPath}");
        var revision = string.IsNullOrWhiteSpace(repository.RequestedRevision) ? "HEAD" : repository.RequestedRevision.Trim();
        var resolvedRevision = (await RunGitAsync(repository.RootPath, ["rev-parse", "--verify", $"{revision}^{{commit}}"], cancellationToken)).Trim();
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "code-context-engine-snapshots", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        var archive = Path.Combine(temporaryRoot, "snapshot.zip");
        try
        {
            await RunGitAsync(repository.RootPath, ["archive", "--format=zip", $"--output={archive}", resolvedRevision], cancellationToken);
            ZipFile.ExtractToDirectory(archive, temporaryRoot);
            File.Delete(archive);
            return new SourceSnapshot(temporaryRoot, resolvedRevision, IsTemporary: true);
        }
        catch
        {
            if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, recursive: true);
            throw;
        }
    }

    public ValueTask ReleaseSnapshotAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.IsTemporary && Directory.Exists(snapshot.RootPath)) Directory.Delete(snapshot.RootPath, recursive: true);
        return ValueTask.CompletedTask;
    }

    private static async Task<string> RunGitAsync(string rootPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("git") { WorkingDirectory = rootPath, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException($"Git could not resolve the requested commit in {rootPath}: {error.Trim()}");
        return output;
    }
}

/// <summary>Selects the local working tree or an immutable local Git commit according to repository registration.</summary>
public sealed class LocalSourceSnapshotProvider(LocalFolderSourceSnapshotProvider folders, LocalGitCommitSourceSnapshotProvider git) : ISourceSnapshotProvider
{
    public Task<SourceSnapshot> GetSnapshotAsync(RepositoryRecord repository, CancellationToken cancellationToken = default) => repository.SourceMode switch
    {
        RepositorySourceMode.WorkingTree => folders.GetSnapshotAsync(repository, cancellationToken),
        RepositorySourceMode.GitCommit => git.GetSnapshotAsync(repository, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(repository.SourceMode), repository.SourceMode, "Unknown repository source mode.")
    };

    public ValueTask ReleaseSnapshotAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default) => snapshot.IsTemporary
        ? git.ReleaseSnapshotAsync(snapshot, cancellationToken)
        : folders.ReleaseSnapshotAsync(snapshot, cancellationToken);
}

/// <summary>Local background worker that serializes duplicate requests per repository while preserving the queue boundary used by hosted deployments.</summary>
public sealed class InProcessIndexJobQueue(ICodeContextEngine engine, ILogger<InProcessIndexJobQueue> logger) : BackgroundService, IIndexJobQueue
{
    private readonly Channel<IndexRequest> _requests = Channel.CreateUnbounded<IndexRequest>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ConcurrentDictionary<long, byte> _scheduled = new();

    public Task EnqueueAsync(IndexRequest request, CancellationToken cancellationToken = default)
    {
        if (_scheduled.TryAdd(request.RepositoryId, 0)) return _requests.Writer.WriteAsync(request, cancellationToken).AsTask();
        logger.LogDebug("Index request for repository {RepositoryId} is already queued or running.", request.RepositoryId);
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in _requests.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await engine.IndexAsync(request.RepositoryId, stoppingToken);
                logger.LogInformation("Completed queued index request for repository {RepositoryId} ({Reason}).", request.RepositoryId, request.Reason);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Queued index request failed for repository {RepositoryId} ({Reason}).", request.RepositoryId, request.Reason); }
            finally { _scheduled.TryRemove(request.RepositoryId, out _); }
        }
    }
}
