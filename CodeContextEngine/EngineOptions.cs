namespace CodeContextEngine;

public sealed class EngineOptions
{
    public const string SectionName = "CodeContext";
    public string DatabasePath { get; init; } = Path.Combine(".code-context", "code-context.db");
    public int MaximumFileBytes { get; init; } = 1_500_000;
    public string[] ExcludedDirectories { get; init; } = [".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "dist", "build"];
}

public sealed class DashboardSecurityOptions
{
    public const string SectionName = "DashboardSecurity";

    /// <summary>When set, every dashboard write must send this value in X-Code-Context-Key.</summary>
    public string? AdminApiKey { get; init; }
    public bool AllowNativeFolderPicker { get; init; } = true;
}
