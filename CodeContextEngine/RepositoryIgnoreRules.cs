namespace CodeContextEngine;

/// <summary>Small, predictable subset of .gitignore plus a repository-local .code-contextignore file.</summary>
internal sealed class RepositoryIgnoreRules
{
    private readonly string _root;
    private readonly HashSet<string> _excludedDirectories;
    private readonly string[] _patterns;

    public RepositoryIgnoreRules(string root, IEnumerable<string> excludedDirectories)
    {
        _root = Path.GetFullPath(root);
        _excludedDirectories = excludedDirectories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _patterns = [.. ReadPatterns(".gitignore"), .. ReadPatterns(".code-contextignore")];
    }

    public bool IsIgnored(string path, bool isDirectory)
    {
        var relative = Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');
        var name = Path.GetFileName(path);
        if (isDirectory && _excludedDirectories.Contains(name)) return true;
        foreach (var rawPattern in _patterns)
        {
            if (rawPattern.StartsWith('!')) continue; // Negation needs full gitignore precedence; do not claim support for it.
            var pattern = rawPattern.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            if (pattern.Contains('/'))
            {
                if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, relative, ignoreCase: true)) return true;
            }
            else if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) return true;
        }
        return false;
    }

    private IEnumerable<string> ReadPatterns(string fileName)
    {
        var file = Path.Combine(_root, fileName);
        if (!File.Exists(file)) return [];
        try
        {
            return File.ReadLines(file).Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#'));
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
