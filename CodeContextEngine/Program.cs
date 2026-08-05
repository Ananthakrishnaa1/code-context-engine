using CodeContextEngine;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using System.Text.Json.Serialization;

if (args.Contains("--stdio", StringComparer.OrdinalIgnoreCase))
{
    var hostBuilder = Host.CreateApplicationBuilder(args.Where(arg => !string.Equals(arg, "--stdio", StringComparison.OrdinalIgnoreCase)).ToArray());
    ConfigureServices(hostBuilder.Services, hostBuilder.Configuration);
    hostBuilder.Logging.ClearProviders();
    hostBuilder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Information);
    hostBuilder.Services.AddMcpServer().WithStdioServerTransport().WithTools<ContextMcpTools>();
    await hostBuilder.Build().RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["Urls"] ?? "http://127.0.0.1:7071");
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
ConfigureServices(builder.Services, builder.Configuration);
builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools<ContextMcpTools>();
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/dashboard")
        && !HttpMethods.IsGet(context.Request.Method)
        && !HttpMethods.IsHead(context.Request.Method))
    {
        var security = context.RequestServices.GetRequiredService<IOptions<DashboardSecurityOptions>>().Value;
        if (!string.IsNullOrWhiteSpace(security.AdminApiKey)
            && !string.Equals(context.Request.Headers["X-Code-Context-Key"], security.AdminApiKey, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "A valid X-Code-Context-Key is required for dashboard write operations." });
            return;
        }
    }
    await next(context);
});
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var status = exception switch { KeyNotFoundException => StatusCodes.Status404NotFound, DirectoryNotFoundException => StatusCodes.Status400BadRequest, ArgumentException => StatusCodes.Status400BadRequest, _ => StatusCodes.Status500InternalServerError };
    await Results.Problem(statusCode: status, title: status == 500 ? "Unexpected server error" : exception?.Message).ExecuteAsync(context);
}));
app.MapGet("/health", async (IIndexStore store, CancellationToken ct) =>
    await store.IsHealthyAsync(ct)
        ? Results.Ok(new { status = "ok", service = "code-context-engine", database = "ok" })
        : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The index database is not healthy."));
app.MapMcp("/mcp");

var dashboard = app.MapGroup("/api/dashboard");
dashboard.MapGet("/summary", async (ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetSummaryAsync(ct)));
dashboard.MapGet("/repositories", async (ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetRepositoriesAsync(ct)));
dashboard.MapPost("/folder-picker", async (NativeFolderPicker picker, IOptions<DashboardSecurityOptions> security, CancellationToken ct) =>
{
    if (!security.Value.AllowNativeFolderPicker) return Results.NotFound();
    var path = await picker.PickAsync(ct);
    return path is null ? Results.NoContent() : Results.Ok(new { rootPath = path });
});
dashboard.MapPost("/repositories", async Task<Results<Created<RepositoryRecord>, BadRequest<string>>> (RepositoryRegistration request, ICodeContextEngine engine, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.RootPath)) return TypedResults.BadRequest("rootPath is required.");
    var repository = await engine.RegisterRepositoryAsync(request, ct); return TypedResults.Created($"/api/dashboard/repositories/{repository.Id}", repository);
});
dashboard.MapPost("/repositories/{id:long}/reindex", async (long id, IIndexJobQueue queue, CancellationToken ct) =>
{
    await queue.EnqueueAsync(new IndexRequest(id, "dashboard", DateTimeOffset.UtcNow), ct);
    return Results.Accepted($"/api/dashboard/repositories/{id}/index");
});
dashboard.MapGet("/repositories/{id:long}/index", async (long id, ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetJobsAsync(id, ct)));
dashboard.MapGet("/index-jobs", async (ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetJobsAsync(null, ct)));
dashboard.MapGet("/query-traces", async (int? limit, ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetQueryTracesAsync(limit ?? 50, ct)));
dashboard.MapGet("/symbols", async (string repositoryRoot, string? query, int? limit, ICodeContextEngine engine, CancellationToken ct) =>
    Results.Ok(await engine.FindSymbolsAsync(repositoryRoot, query ?? string.Empty, limit ?? 25, ct)));
dashboard.MapGet("/graph", async (string repositoryRoot, string symbol, int? depth, ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetGraphAsync(repositoryRoot, symbol, depth ?? 2, ct)));
dashboard.MapGet("/visualizations", async (string repositoryRoot, ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetVisualizationDataAsync(repositoryRoot, ct)));
dashboard.MapGet("/sessions", async (ICodeContextEngine engine, CancellationToken ct) => Results.Ok(await engine.GetSessionsAsync(ct)));
dashboard.MapDelete("/sessions/{id}", async (string id, ICodeContextEngine engine, CancellationToken ct) => await engine.ClearSessionAsync(id, ct) ? Results.NoContent() : Results.NotFound());

await app.RunAsync();

static void ConfigureServices(IServiceCollection services, IConfiguration configuration)
{
    services.AddOptions<EngineOptions>().Bind(configuration.GetSection(EngineOptions.SectionName)).Validate(options => options.MaximumFileBytes > 0, "MaximumFileBytes must be positive.").ValidateOnStart();
    services.AddOptions<DashboardSecurityOptions>().Bind(configuration.GetSection(DashboardSecurityOptions.SectionName));
    services.AddSingleton<SqliteIndexStore>();
    services.AddSingleton<IIndexStore>(provider => provider.GetRequiredService<SqliteIndexStore>());
    services.AddSingleton<LocalFolderSourceSnapshotProvider>();
    services.AddSingleton<LocalGitCommitSourceSnapshotProvider>();
    services.AddSingleton<ISourceSnapshotProvider, LocalSourceSnapshotProvider>();
    services.AddHttpClient<IEmbeddingProvider, OllamaEmbeddingProvider>();
    services.AddSingleton<NativeFolderPicker>();
    services.AddSingleton<ICodeContextEngine, CodeContextEngineService>();
    services.AddSingleton<InProcessIndexJobQueue>();
    services.AddSingleton<IIndexJobQueue>(provider => provider.GetRequiredService<InProcessIndexJobQueue>());
    services.AddHostedService(provider => provider.GetRequiredService<InProcessIndexJobQueue>());
    services.AddHostedService<RepositoryWatchService>();
}
