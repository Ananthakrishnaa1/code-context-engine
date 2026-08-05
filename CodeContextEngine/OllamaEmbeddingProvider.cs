using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace CodeContextEngine;

public interface IEmbeddingProvider
{
    bool IsEnabled { get; }
    string Model { get; }
    Task<float[]?> CreateEmbeddingAsync(string input, CancellationToken cancellationToken);
}

/// <summary>Generates local embeddings through Ollama's /api/embed endpoint.</summary>
public sealed class OllamaEmbeddingProvider(HttpClient httpClient, IOptions<EngineOptions> options, ILogger<OllamaEmbeddingProvider> logger) : IEmbeddingProvider
{
    private readonly EngineOptions _options = options.Value;

    public bool IsEnabled => _options.SemanticSearchEnabled;
    public string Model => _options.EmbeddingModel;

    public async Task<float[]?> CreateEmbeddingAsync(string input, CancellationToken cancellationToken)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(input)) return null;
        var endpoint = new Uri(new Uri(_options.OllamaEndpoint.TrimEnd('/') + "/"), "api/embed");
        using var response = await httpClient.PostAsJsonAsync(endpoint, new OllamaEmbedRequest(Model, [input]), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("Ollama embedding request for {Model} failed with {StatusCode}: {Detail}", Model, response.StatusCode, detail);
            return null;
        }

        var result = await response.Content.ReadFromJsonAsync<OllamaEmbedResponse>(cancellationToken: cancellationToken);
        var vector = result?.Embeddings?.SingleOrDefault();
        if (vector is null or { Length: 0 })
        {
            logger.LogWarning("Ollama returned no embedding vector for {Model}.", Model);
            return null;
        }
        return vector;
    }

    private sealed record OllamaEmbedRequest([property: JsonPropertyName("model")] string Model, [property: JsonPropertyName("input")] string[] Input);
    private sealed record OllamaEmbedResponse([property: JsonPropertyName("embeddings")] float[][]? Embeddings);
}

public sealed class DisabledEmbeddingProvider : IEmbeddingProvider
{
    public bool IsEnabled => false;
    public string Model => "disabled";
    public Task<float[]?> CreateEmbeddingAsync(string input, CancellationToken cancellationToken) => Task.FromResult<float[]?>(null);
}
