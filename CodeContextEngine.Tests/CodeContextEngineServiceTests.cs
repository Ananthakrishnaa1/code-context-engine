using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeContextEngine.Tests;

public sealed class CodeContextEngineServiceTests : IAsyncLifetime
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "code-context-engine-tests", Guid.NewGuid().ToString("N"));
    private CodeContextEngineService _engine = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_workspace);
        await File.WriteAllTextAsync(Path.Combine(_workspace, ".code-contextignore"), "Ignored.cs\n");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Contracts.cs"), "namespace Demo; public interface IOrderStore { void Save(); }");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Services.cs"), "namespace Demo; public sealed class OrderService(IOrderStore store) { public void Place() { store.Save(); } }");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "Ignored.cs"), "namespace Demo; public sealed class ShouldNotBeIndexed { }");
        var options = Options.Create(new EngineOptions { DatabasePath = Path.Combine(_workspace, "index", "engine.db") });
        _engine = new CodeContextEngineService(new SqliteIndexStore(options), options, NullLogger<CodeContextEngineService>.Instance);
        await _engine.IndexPathAsync(_workspace);
    }

    [Fact]
    public async Task Indexes_semantic_calls_and_honors_repository_ignore_rules()
    {
        var symbols = await _engine.FindSymbolsAsync(_workspace, "OrderService");
        var callers = await _engine.FindReferencesAsync(_workspace, "IOrderStore.Save");
        var ignored = await _engine.FindSymbolsAsync(_workspace, "ShouldNotBeIndexed");

        Assert.Contains(symbols, symbol => symbol.Path == "Services.cs" && symbol.Kind == "Class");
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
    public async Task Builds_a_bounded_context_and_records_trace()
    {
        var result = await _engine.BuildContextAsync(_workspace, "OrderService Place Save", 256);
        var traces = await _engine.GetQueryTracesAsync();

        Assert.InRange(result.EstimatedTokens, 1, 256);
        Assert.NotEmpty(result.Snippets);
        Assert.Contains(traces, trace => trace.Id == result.TraceId && trace.Tool == "build_context");
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true);
        return Task.CompletedTask;
    }
}
