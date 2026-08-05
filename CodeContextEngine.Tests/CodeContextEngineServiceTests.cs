using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace CodeContextEngine.Tests;

public sealed class CodeContextEngineServiceTests : IAsyncLifetime
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "code-context-engine-tests", Guid.NewGuid().ToString("N"));
    private readonly string _secondWorkspace = Path.Combine(Path.GetTempPath(), "code-context-engine-tests", Guid.NewGuid().ToString("N"));
    private CodeContextEngineService _engine = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_workspace);
        await File.WriteAllTextAsync(Path.Combine(_workspace, ".code-contextignore"), "Ignored.cs\n");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Contracts.cs"), "namespace Demo; public interface IOrderStore { void Save(); }");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Services.cs"), "namespace Demo; public sealed class OrderService(IOrderStore store) { public void Place() { store.Save(); } }");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "MainWindow.xaml"), """
            <Window x:Class="Demo.MainWindow" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Button x:Name="SaveButton" Click="Save_Click" MouseDown="Save_MouseDown" Content="{Binding ElementName=SaveButton, Path = SaveLabel}" />
            </Window>
            """);
        await File.WriteAllTextAsync(Path.Combine(_workspace, "MainWindow.xaml.cs"), "namespace Demo; public partial class MainWindow { public void Save_Click() { } public void Save_MouseDown() { } }");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Ignored.cs"), "namespace Demo; public sealed class ShouldNotBeIndexed { }");
        var options = Options.Create(new EngineOptions { DatabasePath = Path.Combine(_workspace, "index", "engine.db") });
        _engine = new CodeContextEngineService(new SqliteIndexStore(options), new LocalFolderSourceSnapshotProvider(), new DisabledEmbeddingProvider(), options, NullLogger<CodeContextEngineService>.Instance);
        await _engine.IndexPathAsync(_workspace);
        Directory.CreateDirectory(_secondWorkspace);
        await File.WriteAllTextAsync(Path.Combine(_secondWorkspace, "Warehouse.cs"), "namespace Warehouse; public sealed class WarehouseService { public void Receive() { } }");
        await _engine.IndexPathAsync(_secondWorkspace);
    }

    [Fact]
    public async Task Indexes_semantic_calls_and_honors_repository_ignore_rules()
    {
        var symbols = await _engine.FindSymbolsAsync(_workspace, "OrderService");
        var callers = await _engine.FindReferencesAsync(_workspace, "IOrderStore.Save");
        var ignored = await _engine.FindSymbolsAsync(_workspace, "ShouldNotBeIndexed");

        Assert.Contains(symbols, symbol => symbol.Path == "Services.cs" && symbol.Kind == "Class");
        Assert.All(symbols, symbol => Assert.Equal(_workspace, symbol.RepositoryRoot));
        Assert.Contains(callers, symbol => symbol.QualifiedName.Contains("OrderService.Place", StringComparison.Ordinal));
        Assert.Empty(ignored);
    }

    [Fact]
    public async Task Finds_related_files_and_change_impact_from_indexed_symbols()
    {
        var related = await _engine.GetRelatedFilesAsync(_workspace, "Services.cs");
        var impact = await _engine.GetChangeImpactAsync(_workspace, ["Contracts.cs"]);

        Assert.Contains("Contracts.cs", related);
        Assert.Contains("Services.cs", impact);
    }

    [Fact]
    public async Task Returns_the_requested_symbol_as_a_graph_node()
    {
        var graph = await _engine.GetGraphAsync(_workspace, "Demo.OrderService");

        Assert.Contains(graph.Nodes, node => node.QualifiedName == "Demo.OrderService");
        Assert.Contains(graph.Edges, edge => edge.SourceQualifiedName.Contains("OrderService.Place", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Returns_file_and_resolved_module_metrics_for_dashboard_visualizations()
    {
        var visualizations = await _engine.GetVisualizationDataAsync(_workspace);

        Assert.Contains(visualizations.Files, file => file.Path == "Services.cs" && file.SymbolCount > 0 && file.OutgoingRelationships > 0);
        Assert.NotEmpty(visualizations.ModuleDependencies);
    }

    [Fact]
    public async Task Indexes_xaml_views_and_links_them_to_code_behind_and_event_handlers()
    {
        var views = await _engine.FindSymbolsAsync(_workspace, "MainWindow");
        var eventReferences = await _engine.FindReferencesAsync(_workspace, "Demo.MainWindow.Save_Click");
        var mouseHandlerReferences = await _engine.FindReferencesAsync(_workspace, "Demo.MainWindow.Save_MouseDown");
        var bindingReferences = await _engine.FindReferencesAsync(_workspace, "Binding:SaveLabel");
        var relatedToMarkup = await _engine.GetRelatedFilesAsync(_workspace, "MainWindow.xaml");
        var relatedToCodeBehind = await _engine.GetRelatedFilesAsync(_workspace, "MainWindow.xaml.cs");
        var markupImpact = await _engine.GetChangeImpactAsync(_workspace, ["MainWindow.xaml"]);

        Assert.Contains(views, symbol => symbol.Path == "MainWindow.xaml" && symbol.Kind == "XamlView");
        Assert.Contains(views, symbol => symbol.Path == "MainWindow.xaml.cs" && symbol.Kind == "Class");
        Assert.Contains(eventReferences, symbol => symbol.Path == "MainWindow.xaml" && symbol.Kind == "XamlElement");
        Assert.Contains(mouseHandlerReferences, symbol => symbol.Path == "MainWindow.xaml" && symbol.Kind == "XamlElement");
        Assert.Contains(bindingReferences, symbol => symbol.Path == "MainWindow.xaml" && symbol.Kind == "XamlElement");
        Assert.Contains("MainWindow.xaml.cs", relatedToMarkup);
        Assert.Contains("MainWindow.xaml", relatedToCodeBehind);
        Assert.Contains("MainWindow.xaml.cs", markupImpact);
    }

    [Fact]
    public async Task Removing_xaml_removes_its_code_behind_relationship()
    {
        var markupPath = Path.Combine(_workspace, "MainWindow.xaml");
        var markup = await File.ReadAllTextAsync(markupPath);
        try
        {
            File.Delete(markupPath);
            await _engine.IndexPathAsync(_workspace);

            var related = await _engine.GetRelatedFilesAsync(_workspace, "MainWindow.xaml.cs");
            var dependencyChain = await _engine.GetDependencyChainAsync(_workspace, "Demo.MainWindow");

            Assert.DoesNotContain("MainWindow.xaml", related);
            Assert.DoesNotContain(dependencyChain, relationship => relationship.Kind == "code-behind-for");
        }
        finally
        {
            await File.WriteAllTextAsync(markupPath, markup);
            await _engine.IndexPathAsync(_workspace);
        }
    }

    [Fact]
    public async Task Malformed_xaml_does_not_fail_the_index()
    {
        var brokenPath = Path.Combine(_workspace, "Broken.xaml");
        try
        {
            await File.WriteAllTextAsync(brokenPath, "<Window><Button></Window>");

            var result = await _engine.IndexPathAsync(_workspace);

            Assert.Equal("completed", result.Job.Status);
        }
        finally
        {
            File.Delete(brokenPath);
            await _engine.IndexPathAsync(_workspace);
        }
    }

    [Fact]
    public async Task Builds_a_bounded_context_and_records_trace()
    {
        var result = await _engine.BuildContextAsync(_workspace, "OrderService Place Save", 256);
        var traces = await _engine.GetQueryTracesAsync();

        Assert.InRange(result.EstimatedTokens, 1, 256);
        Assert.NotEmpty(result.Snippets);
        Assert.Contains(traces, trace => trace.Id == result.TraceId && trace.Tool == "build_context");
    }

    [Fact]
    public async Task Builds_context_after_selecting_a_repository_from_a_source_path()
    {
        var result = await _engine.BuildContextAsync(null, "Read Services.cs and extract OrderService property definitions", 1_500);

        Assert.Equal(_workspace, result.Repository);
        Assert.NotEmpty(result.Snippets);
        Assert.Equal("Services.cs", result.Snippets[0].Path);
    }

    [Fact]
    public async Task Selects_the_best_repository_when_the_symbol_is_unique()
    {
        var selection = await _engine.ResolveRepositoryAsync("WarehouseService");
        var symbols = await _engine.FindSymbolsAsync(null, "WarehouseService");

        Assert.Equal(_secondWorkspace, selection.Repository?.RootPath);
        Assert.True(selection.Confidence >= 1_000);
        Assert.Contains(symbols, symbol => symbol.Path == "Warehouse.cs");
    }

    [Fact]
    public async Task Resolves_calls_across_projects_using_the_msbuild_project_graph()
    {
        var shared = Path.Combine(_workspace, "Shared");
        var application = Path.Combine(_workspace, "Application");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(application);
        await File.WriteAllTextAsync(Path.Combine(shared, "Shared.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework><DefineConstants>ENABLE_WORKSPACE</DefineConstants></PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(shared, "IOrderStore.cs"), "#if ENABLE_WORKSPACE\nnamespace Shared; public interface IWorkspaceOnlyStore { void Save(); }\n#endif");
        await File.WriteAllTextAsync(Path.Combine(application, "Application.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Shared/Shared.csproj" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(application, "OrderService.cs"), "namespace Application; public sealed class OrderService(Shared.IWorkspaceOnlyStore store) { public void Place() { store.Save(); } }");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Workspace.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            # Visual Studio Version 17
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Shared", "Shared/Shared.csproj", "{0D8A9A7E-1C8B-4F8E-BD16-8C9287E8D991}"
            EndProject
            Global
            EndGlobal
            """);

        await _engine.IndexPathAsync(_workspace);

        var callers = await _engine.FindReferencesAsync(_workspace, "Shared.IWorkspaceOnlyStore.Save");

        Assert.Contains(callers, symbol => symbol.QualifiedName == "Application.OrderService.Place()");

        await File.WriteAllTextAsync(Path.Combine(shared, "Shared.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework><DefineConstants>DISABLED</DefineConstants></PropertyGroup>
            </Project>
            """);
        var refresh = await _engine.IndexPathAsync(_workspace);
        var refreshedCallers = await _engine.FindReferencesAsync(_workspace, "Shared.IWorkspaceOnlyStore.Save");

        Assert.True(refresh.Job.FilesChanged >= 3);
        Assert.DoesNotContain(refreshedCallers, symbol => symbol.QualifiedName == "Application.OrderService.Place()");
    }

    [Fact]
    public async Task Merges_semantic_results_from_all_loaded_target_frameworks()
    {
        var projectDirectory = Path.Combine(_workspace, "MultiTarget");
        Directory.CreateDirectory(projectDirectory);
        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "MultiTarget.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net9.0;net8.0</TargetFrameworks></PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "TargetSpecific.cs"), """
            namespace MultiTarget;
            #if NET9_0
            public sealed class Net9Only { }
            #endif
            #if NET8_0
            public sealed class Net8Only { }
            #endif
            """);

        await _engine.IndexPathAsync(_workspace);

        Assert.Contains(await _engine.FindSymbolsAsync(_workspace, "Net9Only"), symbol => symbol.Path == "MultiTarget/TargetSpecific.cs");
        Assert.Contains(await _engine.FindSymbolsAsync(_workspace, "Net8Only"), symbol => symbol.Path == "MultiTarget/TargetSpecific.cs");
    }

    [Fact]
    public async Task Indexes_the_source_returned_by_the_snapshot_provider()
    {
        var registeredRoot = Path.Combine(_workspace, "registered-root");
        var snapshotRoot = Path.Combine(_workspace, "snapshot-root");
        Directory.CreateDirectory(registeredRoot);
        Directory.CreateDirectory(snapshotRoot);
        await File.WriteAllTextAsync(Path.Combine(snapshotRoot, "SnapshotOnly.cs"), "namespace Snapshot; public sealed class SnapshotOnlyService { }");
        var options = Options.Create(new EngineOptions { DatabasePath = Path.Combine(_workspace, "snapshot-index", "engine.db") });
        var engine = new CodeContextEngineService(new SqliteIndexStore(options), new FixedSnapshotProvider(snapshotRoot), new DisabledEmbeddingProvider(), options, NullLogger<CodeContextEngineService>.Instance);
        var repository = await engine.RegisterRepositoryAsync(new RepositoryRegistration(registeredRoot));

        await engine.IndexAsync(repository.Id);

        Assert.Contains(await engine.FindSymbolsAsync(registeredRoot, "SnapshotOnlyService"), symbol => symbol.Path == "SnapshotOnly.cs");
    }

    [Fact]
    public async Task In_process_queue_runs_an_enqueued_index_request()
    {
        var repository = (await _engine.GetRepositoriesAsync()).Single(item => item.RootPath == _workspace);
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Queued.cs"), "namespace Demo; public sealed class QueuedFromWorker { }");
        var queue = new InProcessIndexJobQueue(_engine, NullLogger<InProcessIndexJobQueue>.Instance);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            await queue.EnqueueAsync(new IndexRequest(repository.Id, "test", DateTimeOffset.UtcNow));
            for (var attempt = 0; attempt < 30; attempt++)
            {
                if ((await _engine.FindSymbolsAsync(_workspace, "QueuedFromWorker")).Count > 0) return;
                await Task.Delay(100);
            }
            Assert.Fail("The queued index request did not update the index.");
        }
        finally { await queue.StopAsync(CancellationToken.None); queue.Dispose(); }
    }

    [Fact]
    public async Task Git_commit_mode_indexes_the_committed_snapshot_not_dirty_working_tree_files()
    {
        var gitRoot = Path.Combine(_workspace, "git-snapshot");
        Directory.CreateDirectory(gitRoot);
        await File.WriteAllTextAsync(Path.Combine(gitRoot, "Committed.cs"), "namespace Snapshot; public sealed class CommittedSnapshot { }");
        await RunGitAsync(gitRoot, "init");
        await RunGitAsync(gitRoot, "add", ".");
        await RunGitAsync(gitRoot, "-c", "user.name=Code Context Test", "-c", "user.email=test@example.invalid", "commit", "-m", "initial");
        var commit = (await RunGitAsync(gitRoot, "rev-parse", "HEAD")).Trim();
        await File.WriteAllTextAsync(Path.Combine(gitRoot, "Dirty.cs"), "namespace Snapshot; public sealed class DirtyWorkingTreeOnly { }");
        var options = Options.Create(new EngineOptions { DatabasePath = Path.Combine(_workspace, "git-snapshot-index", "engine.db") });
        var engine = new CodeContextEngineService(new SqliteIndexStore(options), new LocalGitCommitSourceSnapshotProvider(), new DisabledEmbeddingProvider(), options, NullLogger<CodeContextEngineService>.Instance);
        var repository = await engine.RegisterRepositoryAsync(new RepositoryRegistration(gitRoot, SourceMode: RepositorySourceMode.GitCommit, Revision: "HEAD"));

        var result = await engine.IndexAsync(repository.Id);
        var refreshedRepository = (await engine.GetRepositoriesAsync()).Single(item => item.Id == repository.Id);

        Assert.Contains(await engine.FindSymbolsAsync(gitRoot, "CommittedSnapshot"), symbol => symbol.Path == "Committed.cs");
        Assert.Empty(await engine.FindSymbolsAsync(gitRoot, "DirtyWorkingTreeOnly"));
        Assert.Equal(commit, result.Job.SourceRevision);
        Assert.Equal(commit, refreshedRepository.LastIndexedRevision);
    }

    [Fact]
    public async Task Blends_semantic_results_when_fts5_has_no_matching_terms()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Payments.cs"), "namespace Demo; public sealed class ChargeProcessor { public void CapturePayment() { } }");
        var options = Options.Create(new EngineOptions { DatabasePath = Path.Combine(_workspace, "semantic-index", "engine.db") });
        var engine = new CodeContextEngineService(new SqliteIndexStore(options), new LocalFolderSourceSnapshotProvider(), new DeterministicEmbeddingProvider(), options, NullLogger<CodeContextEngineService>.Instance);

        await engine.IndexPathAsync(_workspace);
        var results = await engine.SearchCodeAsync(_workspace, "purchase collection");

        Assert.Contains(results, result => result.Path == "Payments.cs");
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true);
        if (Directory.Exists(_secondWorkspace)) Directory.Delete(_secondWorkspace, recursive: true);
        return Task.CompletedTask;
    }

    private sealed class FixedSnapshotProvider(string rootPath) : ISourceSnapshotProvider
    {
        public Task<SourceSnapshot> GetSnapshotAsync(RepositoryRecord repository, CancellationToken cancellationToken = default) => Task.FromResult(new SourceSnapshot(rootPath, "test-snapshot"));
        public ValueTask ReleaseSnapshotAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class DeterministicEmbeddingProvider : IEmbeddingProvider
    {
        public bool IsEnabled => true;
        public string Model => "test-embedding";
        public Task<float[]?> CreateEmbeddingAsync(string input, CancellationToken cancellationToken) =>
            Task.FromResult<float[]?>(input.Contains("CapturePayment", StringComparison.OrdinalIgnoreCase)
                || input.Contains("purchase collection", StringComparison.OrdinalIgnoreCase) ? [1, 0] : [0, 1]);
    }

    private static async Task<string> RunGitAsync(string rootPath, params string[] arguments)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("git") { WorkingDirectory = rootPath, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }
}
