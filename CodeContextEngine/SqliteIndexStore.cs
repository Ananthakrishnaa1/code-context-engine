using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace CodeContextEngine;

/// <summary>SQLite-backed, repository-scoped metadata and FTS5 store.</summary>
public sealed class SqliteIndexStore(IOptions<EngineOptions> options) : IIndexStore
{
    private readonly string _connectionString = CreateConnectionString(options.Value.DatabasePath);
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _initialized;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;
        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;
            await using var connection = Open();
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA foreign_keys=ON;
                CREATE TABLE IF NOT EXISTS SchemaInfo (Id INTEGER PRIMARY KEY CHECK(Id=1), Version INTEGER NOT NULL);
                INSERT OR IGNORE INTO SchemaInfo(Id, Version) VALUES(1, 0);
                CREATE TABLE IF NOT EXISTS Repositories (
                  Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, RootPath TEXT NOT NULL UNIQUE,
                  SourceMode TEXT NOT NULL DEFAULT 'WorkingTree', RequestedRevision TEXT NULL,
                  CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL, LastIndexedUtc TEXT NULL, LastIndexedRevision TEXT NULL, IndexVersion INTEGER NOT NULL DEFAULT 0,
                  ProjectConfigurationHash TEXT NULL);
                CREATE TABLE IF NOT EXISTS Files (
                  Id INTEGER PRIMARY KEY, RepositoryId INTEGER NOT NULL REFERENCES Repositories(Id) ON DELETE CASCADE,
                  Path TEXT NOT NULL, Hash TEXT NOT NULL, LastWriteUtc TEXT NOT NULL, LastIndexedUtc TEXT NOT NULL,
                  UNIQUE(RepositoryId, Path));
                CREATE TABLE IF NOT EXISTS Symbols (
                  Id INTEGER PRIMARY KEY, RepositoryId INTEGER NOT NULL REFERENCES Repositories(Id) ON DELETE CASCADE,
                  FileId INTEGER NOT NULL REFERENCES Files(Id) ON DELETE CASCADE, Name TEXT NOT NULL, QualifiedName TEXT NOT NULL,
                  Kind TEXT NOT NULL, Line INTEGER NOT NULL, Signature TEXT NULL);
                CREATE INDEX IF NOT EXISTS IX_Symbols_Repository_Name ON Symbols(RepositoryId, Name);
                CREATE TABLE IF NOT EXISTS Relationships (
                  Id INTEGER PRIMARY KEY, RepositoryId INTEGER NOT NULL REFERENCES Repositories(Id) ON DELETE CASCADE,
                  SourceSymbolId INTEGER NOT NULL REFERENCES Symbols(Id) ON DELETE CASCADE, TargetName TEXT NOT NULL, Kind TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS IX_Relationships_Repository_Target ON Relationships(RepositoryId, TargetName);
                CREATE VIRTUAL TABLE IF NOT EXISTS FileSearch USING fts5(Path, Content, tokenize='unicode61');
                CREATE TABLE IF NOT EXISTS FileEmbeddings (
                  FileId INTEGER PRIMARY KEY REFERENCES Files(Id) ON DELETE CASCADE,
                  Model TEXT NOT NULL, Dimensions INTEGER NOT NULL, Vector BLOB NOT NULL, IndexedUtc TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS IX_FileEmbeddings_Model ON FileEmbeddings(Model);
                CREATE TABLE IF NOT EXISTS IndexJobs (
                  Id INTEGER PRIMARY KEY, RepositoryId INTEGER NOT NULL REFERENCES Repositories(Id) ON DELETE CASCADE, Kind TEXT NOT NULL,
                  Status TEXT NOT NULL, StartedUtc TEXT NOT NULL, CompletedUtc TEXT NULL, FilesScanned INTEGER NOT NULL DEFAULT 0,
                  FilesChanged INTEGER NOT NULL DEFAULT 0, FilesDeleted INTEGER NOT NULL DEFAULT 0, Error TEXT NULL, SourceRevision TEXT NULL);
                CREATE TABLE IF NOT EXISTS QueryTraces (
                  Id TEXT PRIMARY KEY, RepositoryId INTEGER NOT NULL REFERENCES Repositories(Id) ON DELETE CASCADE, Tool TEXT NOT NULL,
                  Query TEXT NOT NULL, CreatedUtc TEXT NOT NULL, CandidateCount INTEGER NOT NULL, SelectedCount INTEGER NOT NULL,
                  EstimatedTokens INTEGER NOT NULL, LatencyMs INTEGER NOT NULL, DetailsJson TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS Sessions (
                  Id TEXT PRIMARY KEY, RepositoryId INTEGER NOT NULL REFERENCES Repositories(Id) ON DELETE CASCADE, Task TEXT NOT NULL,
                  CreatedUtc TEXT NOT NULL, ExpiresUtc TEXT NOT NULL, PinnedSymbols TEXT NULL);
                CREATE TABLE IF NOT EXISTS AuditEvents (
                  Id INTEGER PRIMARY KEY, OccurredUtc TEXT NOT NULL, Action TEXT NOT NULL, RepositoryId INTEGER NULL, Detail TEXT NOT NULL);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await EnsureRepositoryColumnAsync(connection, "ProjectConfigurationHash", "TEXT NULL", cancellationToken);
            await EnsureRepositoryColumnAsync(connection, "SourceMode", "TEXT NOT NULL DEFAULT 'WorkingTree'", cancellationToken);
            await EnsureRepositoryColumnAsync(connection, "RequestedRevision", "TEXT NULL", cancellationToken);
            await EnsureRepositoryColumnAsync(connection, "LastIndexedRevision", "TEXT NULL", cancellationToken);
            await EnsureIndexJobsColumnAsync(connection, "SourceRevision", "TEXT NULL", cancellationToken);
            command = connection.CreateCommand();
            command.CommandText = "UPDATE SchemaInfo SET Version=5 WHERE Id=1 AND Version < 5;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized = true;
        }
        finally { _schemaLock.Release(); }
    }

    /// <summary>Checks that the local database can be opened without competing with active FTS indexing work.</summary>
    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = Open();
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = "SELECT 1;";
            return (await command.ExecuteScalarAsync(cancellationToken)) is 1L;
        }
        catch (SqliteException) { return false; }
        catch (IOException) { return false; }
    }

    public async Task<RepositoryRecord> GetOrAddRepositoryAsync(RepositoryRegistration registration, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        var normalized = NormalizeRoot(registration.RootPath);
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        var existing = await GetRepositoryByRootAsync(connection, normalized, cancellationToken);
        if (existing is not null)
        {
            if (existing.SourceMode == registration.SourceMode && string.Equals(existing.RequestedRevision, registration.Revision, StringComparison.Ordinal)) return existing;
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE Repositories SET SourceMode=$mode,RequestedRevision=$revision,UpdatedUtc=$now WHERE Id=$id";
            update.Parameters.AddWithValue("$mode", registration.SourceMode.ToString()); update.Parameters.AddWithValue("$revision", (object?)registration.Revision?.Trim() ?? DBNull.Value); update.Parameters.AddWithValue("$now", Iso(DateTimeOffset.UtcNow)); update.Parameters.AddWithValue("$id", existing.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return await GetRepositoryAsync(connection, existing.Id, cancellationToken) ?? throw new InvalidOperationException("Repository source configuration update failed.");
        }
        var now = DateTimeOffset.UtcNow;
        var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO Repositories(Name, RootPath, SourceMode, RequestedRevision, CreatedUtc, UpdatedUtc) VALUES($name,$root,$mode,$revision,$now,$now); SELECT last_insert_rowid();";
        insert.Parameters.AddWithValue("$name", registration.Name?.Trim() is { Length: > 0 } n ? n : Path.GetFileName(normalized));
        insert.Parameters.AddWithValue("$root", normalized);
        insert.Parameters.AddWithValue("$mode", registration.SourceMode.ToString());
        insert.Parameters.AddWithValue("$revision", (object?)registration.Revision?.Trim() ?? DBNull.Value);
        insert.Parameters.AddWithValue("$now", Iso(now));
        var id = (long)(await insert.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("Repository creation failed."));
        await AuditAsync(connection, "repository.registered", id, normalized, cancellationToken);
        return new RepositoryRecord(id, registration.Name?.Trim() is { Length: > 0 } display ? display : Path.GetFileName(normalized), normalized, registration.SourceMode, registration.Revision?.Trim(), now, now, null, null, 0);
    }

    public async Task<RepositoryRecord?> GetRepositoryByRootAsync(string rootPath, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        return await GetRepositoryByRootAsync(connection, NormalizeRoot(rootPath), cancellationToken);
    }

    public async Task<RepositoryRecord?> GetRepositoryAsync(long id, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        return await GetRepositoryAsync(connection, id, cancellationToken);
    }

    public async Task<IReadOnlyList<RepositoryRecord>> GetRepositoriesAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken); await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "SELECT Id,Name,RootPath,SourceMode,RequestedRevision,CreatedUtc,UpdatedUtc,LastIndexedUtc,LastIndexedRevision,IndexVersion FROM Repositories ORDER BY Name";
        var result = new List<RepositoryRecord>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadRepository(reader)); return result;
    }

    public async Task<IndexJobRecord> CreateJobAsync(long repositoryId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken); await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow; var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO IndexJobs(RepositoryId,Kind,Status,StartedUtc) VALUES($repo,'incremental','running',$now); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$now", Iso(now));
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("Index job creation failed."));
        return new IndexJobRecord(id, repositoryId, "incremental", "running", now, null, 0, 0, 0, null);
    }

    public async Task<FileState?> GetFileAsync(long repositoryId, string path, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Hash FROM Files WHERE RepositoryId=$repo AND Path=$path"; command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$path", path);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken); return await reader.ReadAsync(cancellationToken) ? new FileState(reader.GetInt64(0), reader.GetString(1)) : null;
    }

    public async Task<string?> GetProjectConfigurationHashAsync(long repositoryId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "SELECT ProjectConfigurationHash FROM Repositories WHERE Id=$id"; command.Parameters.AddWithValue("$id", repositoryId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : (string)value;
    }

    public async Task SetProjectConfigurationHashAsync(long repositoryId, string? hash, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "UPDATE Repositories SET ProjectConfigurationHash=$hash WHERE Id=$id"; command.Parameters.AddWithValue("$id", repositoryId); command.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertFileAsync(long repositoryId, IndexedFile file, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); await using var transaction = connection.BeginTransaction();
        var get = connection.CreateCommand(); get.Transaction = transaction; get.CommandText = "SELECT Id FROM Files WHERE RepositoryId=$repo AND Path=$path";
        get.Parameters.AddWithValue("$repo", repositoryId); get.Parameters.AddWithValue("$path", file.RelativePath);
        var existing = await get.ExecuteScalarAsync(cancellationToken);
        long fileId;
        if (existing is long id)
        {
            fileId = id;
            var clearRelationships = connection.CreateCommand(); clearRelationships.Transaction = transaction;
            clearRelationships.CommandText = "DELETE FROM Relationships WHERE RepositoryId=$repo AND SourceSymbolId IN (SELECT Id FROM Symbols WHERE FileId=$file);";
            clearRelationships.Parameters.AddWithValue("$repo", repositoryId); clearRelationships.Parameters.AddWithValue("$file", fileId); await clearRelationships.ExecuteNonQueryAsync(cancellationToken);
            var clearSymbols = connection.CreateCommand(); clearSymbols.Transaction = transaction; clearSymbols.CommandText = "DELETE FROM Symbols WHERE FileId=$file"; clearSymbols.Parameters.AddWithValue("$file", fileId); await clearSymbols.ExecuteNonQueryAsync(cancellationToken);
            var clearEmbedding = connection.CreateCommand(); clearEmbedding.Transaction = transaction; clearEmbedding.CommandText = "DELETE FROM FileEmbeddings WHERE FileId=$file"; clearEmbedding.Parameters.AddWithValue("$file", fileId); await clearEmbedding.ExecuteNonQueryAsync(cancellationToken);
            var update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = "UPDATE Files SET Hash=$hash,LastWriteUtc=$write,LastIndexedUtc=$indexed WHERE Id=$id"; update.Parameters.AddWithValue("$hash", file.Hash); update.Parameters.AddWithValue("$write", Iso(file.LastWriteUtc)); update.Parameters.AddWithValue("$indexed", Iso(DateTimeOffset.UtcNow)); update.Parameters.AddWithValue("$id", fileId); await update.ExecuteNonQueryAsync(cancellationToken);
            var removeFts = connection.CreateCommand(); removeFts.Transaction = transaction; removeFts.CommandText = "DELETE FROM FileSearch WHERE rowid=$id"; removeFts.Parameters.AddWithValue("$id", fileId); await removeFts.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            var insert = connection.CreateCommand(); insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Files(RepositoryId,Path,Hash,LastWriteUtc,LastIndexedUtc) VALUES($repo,$path,$hash,$write,$indexed); SELECT last_insert_rowid();";
            insert.Parameters.AddWithValue("$repo", repositoryId); insert.Parameters.AddWithValue("$path", file.RelativePath); insert.Parameters.AddWithValue("$hash", file.Hash); insert.Parameters.AddWithValue("$write", Iso(file.LastWriteUtc)); insert.Parameters.AddWithValue("$indexed", Iso(DateTimeOffset.UtcNow)); fileId = (long)(await insert.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("File creation failed."));
        }
        var fts = connection.CreateCommand(); fts.Transaction = transaction; fts.CommandText = "INSERT INTO FileSearch(rowid,Path,Content) VALUES($id,$path,$content)"; fts.Parameters.AddWithValue("$id", fileId); fts.Parameters.AddWithValue("$path", file.RelativePath); fts.Parameters.AddWithValue("$content", file.Content); await fts.ExecuteNonQueryAsync(cancellationToken);
        foreach (var symbol in file.Symbols)
        {
            var insertSymbol = connection.CreateCommand(); insertSymbol.Transaction = transaction;
            insertSymbol.CommandText = "INSERT INTO Symbols(RepositoryId,FileId,Name,QualifiedName,Kind,Line,Signature) VALUES($repo,$file,$name,$qualified,$kind,$line,$signature); SELECT last_insert_rowid();";
            insertSymbol.Parameters.AddWithValue("$repo", repositoryId); insertSymbol.Parameters.AddWithValue("$file", fileId); insertSymbol.Parameters.AddWithValue("$name", symbol.Name); insertSymbol.Parameters.AddWithValue("$qualified", symbol.QualifiedName); insertSymbol.Parameters.AddWithValue("$kind", symbol.Kind); insertSymbol.Parameters.AddWithValue("$line", symbol.Line); insertSymbol.Parameters.AddWithValue("$signature", (object?)symbol.Signature ?? DBNull.Value);
            var symbolId = (long)(await insertSymbol.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("Symbol creation failed."));
            foreach (var relation in symbol.Relationships)
            {
                var insertRelation = connection.CreateCommand(); insertRelation.Transaction = transaction;
                insertRelation.CommandText = "INSERT INTO Relationships(RepositoryId,SourceSymbolId,TargetName,Kind) VALUES($repo,$source,$target,$kind)"; insertRelation.Parameters.AddWithValue("$repo", repositoryId); insertRelation.Parameters.AddWithValue("$source", symbolId); insertRelation.Parameters.AddWithValue("$target", relation.TargetName); insertRelation.Parameters.AddWithValue("$kind", relation.Kind); await insertRelation.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> HasEmbeddingAsync(long repositoryId, string path, string model, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM FileEmbeddings e JOIN Files f ON f.Id=e.FileId WHERE f.RepositoryId=$repo AND f.Path=$path AND e.Model=$model LIMIT 1;";
        command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$path", path); command.Parameters.AddWithValue("$model", model);
        return (await command.ExecuteScalarAsync(cancellationToken)) is not null;
    }

    public async Task UpsertEmbeddingAsync(long repositoryId, string path, string model, IReadOnlyList<float> vector, CancellationToken cancellationToken)
    {
        if (vector.Count == 0) return;
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO FileEmbeddings(FileId,Model,Dimensions,Vector,IndexedUtc)
            SELECT Id,$model,$dimensions,$vector,$indexed FROM Files WHERE RepositoryId=$repo AND Path=$path
            ON CONFLICT(FileId) DO UPDATE SET Model=excluded.Model,Dimensions=excluded.Dimensions,Vector=excluded.Vector,IndexedUtc=excluded.IndexedUtc;
            """;
        command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$path", path); command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$dimensions", vector.Count); command.Parameters.AddWithValue("$vector", SerializeVector(vector)); command.Parameters.AddWithValue("$indexed", Iso(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteMissingFilesAsync(long repositoryId, IReadOnlySet<string> paths, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT Id,Path FROM Files WHERE RepositoryId=$repo"; command.Parameters.AddWithValue("$repo", repositoryId);
        var stale = new List<long>(); await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) while (await reader.ReadAsync(cancellationToken)) if (!paths.Contains(reader.GetString(1))) stale.Add(reader.GetInt64(0));
        foreach (var id in stale) { var deleteFts = connection.CreateCommand(); deleteFts.CommandText = "DELETE FROM FileSearch WHERE rowid=$id; DELETE FROM Files WHERE Id=$id;"; deleteFts.Parameters.AddWithValue("$id", id); await deleteFts.ExecuteNonQueryAsync(cancellationToken); }
        return stale.Count;
    }

    public async Task<IndexJobRecord> CompleteJobAsync(IndexJobRecord job, int scanned, int changed, int deleted, Exception? error, string? sourceRevision, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var completed = DateTimeOffset.UtcNow; var status = error is null ? "completed" : "failed";
        var command = connection.CreateCommand(); command.CommandText = "UPDATE IndexJobs SET Status=$status,CompletedUtc=$completed,FilesScanned=$scanned,FilesChanged=$changed,FilesDeleted=$deleted,Error=$error,SourceRevision=$revision WHERE Id=$id; UPDATE Repositories SET UpdatedUtc=$completed,LastIndexedUtc=CASE WHEN $status='completed' THEN $completed ELSE LastIndexedUtc END,LastIndexedRevision=CASE WHEN $status='completed' THEN $revision ELSE LastIndexedRevision END,IndexVersion=CASE WHEN $status='completed' THEN IndexVersion+1 ELSE IndexVersion END WHERE Id=$repo;";
        command.Parameters.AddWithValue("$status", status); command.Parameters.AddWithValue("$completed", Iso(completed)); command.Parameters.AddWithValue("$scanned", scanned); command.Parameters.AddWithValue("$changed", changed); command.Parameters.AddWithValue("$deleted", deleted); command.Parameters.AddWithValue("$error", (object?)error?.Message ?? DBNull.Value); command.Parameters.AddWithValue("$revision", (object?)sourceRevision ?? DBNull.Value); command.Parameters.AddWithValue("$id", job.Id); command.Parameters.AddWithValue("$repo", job.RepositoryId); await command.ExecuteNonQueryAsync(cancellationToken); await AuditAsync(connection, error is null ? "index.completed" : "index.failed", job.RepositoryId, $"job={job.Id}; changed={changed}; deleted={deleted}; revision={sourceRevision ?? "working-tree"}", cancellationToken);
        return job with { Status = status, CompletedUtc = completed, FilesScanned = scanned, FilesChanged = changed, FilesDeleted = deleted, Error = error?.Message, SourceRevision = sourceRevision };
    }

    public async Task<IReadOnlyList<CodeSearchResult>> SearchAsync(long repositoryId, string query, int limit, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand();
        command.CommandText = "SELECT f.Path,snippet(FileSearch,1,'','', ' … ', 28),bm25(FileSearch),f.LastIndexedUtc FROM FileSearch JOIN Files f ON f.Id=FileSearch.rowid WHERE FileSearch MATCH $query AND f.RepositoryId=$repo ORDER BY bm25(FileSearch) LIMIT $limit;";
        command.Parameters.AddWithValue("$query", ToFtsQuery(query)); command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100)); var results = new List<CodeSearchResult>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) results.Add(new(reader.GetString(0), reader.GetString(1), -reader.GetDouble(2), ParseDate(reader.GetString(3)))); return results;
    }

    public async Task<IReadOnlyList<CodeSearchResult>> SearchSemanticAsync(long repositoryId, string model, IReadOnlyList<float> queryVector, int limit, CancellationToken cancellationToken)
    {
        if (queryVector.Count == 0) return [];
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT f.Path,f.LastIndexedUtc,e.Vector FROM FileEmbeddings e JOIN Files f ON f.Id=e.FileId WHERE f.RepositoryId=$repo AND e.Model=$model;";
        command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$model", model);
        var results = new List<CodeSearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var score = CosineSimilarity(queryVector, DeserializeVector((byte[])reader[2]));
            if (score > 0) results.Add(new CodeSearchResult(reader.GetString(0), string.Empty, score, ParseDate(reader.GetString(1))));
        }
        return results.OrderByDescending(result => result.Score).Take(Math.Clamp(limit, 1, 100)).ToArray();
    }

    public async Task<IReadOnlyList<SymbolRecord>> FindSymbolsAsync(long repositoryId, string name, int limit, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand();
        command.CommandText = "SELECT s.Id,s.RepositoryId,s.FileId,s.Name,s.QualifiedName,s.Kind,f.Path,s.Line,s.Signature FROM Symbols s JOIN Files f ON f.Id=s.FileId WHERE s.RepositoryId=$repo AND (s.Name LIKE $pattern ESCAPE '\\' OR s.QualifiedName LIKE $pattern ESCAPE '\\') ORDER BY CASE WHEN s.Name=$name THEN 0 ELSE 1 END,s.QualifiedName LIMIT $limit;"; command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$name", name); command.Parameters.AddWithValue("$pattern", $"%{EscapeLike(name)}%"); command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100)); return await ReadSymbolsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<SymbolRecord>> FindReferenceSymbolsAsync(long repositoryId, string target, int limit, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT s.Id,s.RepositoryId,s.FileId,s.Name,s.QualifiedName,s.Kind,f.Path,s.Line,s.Signature FROM Relationships r JOIN Symbols s ON s.Id=r.SourceSymbolId JOIN Files f ON f.Id=s.FileId WHERE r.RepositoryId=$repo AND r.TargetName LIKE $target ESCAPE '\\' ORDER BY s.QualifiedName LIMIT $limit;"; command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$target", $"%{EscapeLike(target)}%"); command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100)); return await ReadSymbolsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<RelationshipRecord>> GetRelationsAsync(long repositoryId, string sourceOrTarget, int limit, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT r.Id,r.RepositoryId,r.SourceSymbolId,r.TargetName,r.Kind,s.QualifiedName,f.Path FROM Relationships r JOIN Symbols s ON s.Id=r.SourceSymbolId JOIN Files f ON f.Id=s.FileId WHERE r.RepositoryId=$repo AND (s.Name LIKE $value ESCAPE '\\' OR s.QualifiedName LIKE $value ESCAPE '\\' OR r.TargetName LIKE $value ESCAPE '\\') ORDER BY r.Id LIMIT $limit;"; command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$value", $"%{EscapeLike(sourceOrTarget)}%"); command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500)); return await ReadRelationshipsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<SymbolRecord>> GetSymbolsInPathsAsync(long repositoryId, IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0) return [];
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        var parameters = new List<string>();
        var index = 0;
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).Take(100))
        {
            var parameter = "$path" + index++;
            parameters.Add(parameter);
            command.Parameters.AddWithValue(parameter, path.Replace(Path.DirectorySeparatorChar, '/'));
        }
        command.CommandText = $"SELECT s.Id,s.RepositoryId,s.FileId,s.Name,s.QualifiedName,s.Kind,f.Path,s.Line,s.Signature FROM Symbols s JOIN Files f ON f.Id=s.FileId WHERE s.RepositoryId=$repo AND f.Path IN ({string.Join(',', parameters)}) ORDER BY s.QualifiedName;";
        command.Parameters.AddWithValue("$repo", repositoryId);
        return await ReadSymbolsAsync(command, cancellationToken);
    }

    public async Task<string?> GetFileContentAsync(long repositoryId, string path, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT Content FROM FileSearch JOIN Files f ON f.Id=FileSearch.rowid WHERE f.RepositoryId=$repo AND f.Path=$path"; command.Parameters.AddWithValue("$repo", repositoryId); command.Parameters.AddWithValue("$path", path); return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task TraceAsync(QueryTraceRecord trace, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "INSERT INTO QueryTraces(Id,RepositoryId,Tool,Query,CreatedUtc,CandidateCount,SelectedCount,EstimatedTokens,LatencyMs,DetailsJson) VALUES($id,$repo,$tool,$query,$created,$candidates,$selected,$tokens,$latency,$details)"; command.Parameters.AddWithValue("$id", trace.Id); command.Parameters.AddWithValue("$repo", trace.RepositoryId); command.Parameters.AddWithValue("$tool", trace.Tool); command.Parameters.AddWithValue("$query", trace.Query); command.Parameters.AddWithValue("$created", Iso(trace.CreatedUtc)); command.Parameters.AddWithValue("$candidates", trace.CandidateCount); command.Parameters.AddWithValue("$selected", trace.SelectedCount); command.Parameters.AddWithValue("$tokens", trace.EstimatedTokens); command.Parameters.AddWithValue("$latency", trace.LatencyMs); command.Parameters.AddWithValue("$details", trace.DetailsJson); await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DashboardSummary> GetSummaryAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT (SELECT count(*) FROM Repositories),(SELECT count(*) FROM Files),(SELECT count(*) FROM Symbols),(SELECT count(*) FROM Relationships),(SELECT count(*) FROM IndexJobs WHERE Status='failed'),(SELECT count(*) FROM Sessions WHERE ExpiresUtc>$now),(SELECT max(LastIndexedUtc) FROM Repositories)"; command.Parameters.AddWithValue("$now", Iso(DateTimeOffset.UtcNow)); await using var reader = await command.ExecuteReaderAsync(cancellationToken); await reader.ReadAsync(cancellationToken); return new DashboardSummary(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt32(5), reader.IsDBNull(6) ? null : ParseDate(reader.GetString(6)));
    }

    public async Task<IReadOnlyList<FileStructureMetric>> GetFileStructureMetricsAsync(long repositoryId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.Path,
              (SELECT count(*) FROM Symbols s WHERE s.FileId=f.Id),
              (SELECT count(*) FROM Relationships r JOIN Symbols s ON s.Id=r.SourceSymbolId WHERE s.FileId=f.Id),
              (SELECT count(*) FROM Relationships r JOIN Symbols target ON target.RepositoryId=r.RepositoryId AND target.QualifiedName=r.TargetName WHERE target.FileId=f.Id),
              (SELECT group_concat(Name, char(31)) FROM (SELECT Name FROM Symbols s WHERE s.FileId=f.Id ORDER BY Name LIMIT 80))
            FROM Files f
            WHERE f.RepositoryId=$repo
            ORDER BY 2 DESC, f.Path
            LIMIT 1500;
            """;
        command.Parameters.AddWithValue("$repo", repositoryId);
        var result = new List<FileStructureMetric>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.IsDBNull(4) ? [] : reader.GetString(4).Split('\u001f', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        return result;
    }

    public async Task<IReadOnlyList<(string SourcePath, string TargetPath, string Kind, int RelationshipCount)>> GetResolvedFileDependenciesAsync(long repositoryId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sourceFile.Path, targetFile.Path, r.Kind, count(*)
            FROM Relationships r
            JOIN Symbols source ON source.Id=r.SourceSymbolId
            JOIN Files sourceFile ON sourceFile.Id=source.FileId
            JOIN Symbols target ON target.RepositoryId=r.RepositoryId AND target.QualifiedName=r.TargetName
            JOIN Files targetFile ON targetFile.Id=target.FileId
            WHERE r.RepositoryId=$repo
            GROUP BY sourceFile.Path, targetFile.Path, r.Kind
            ORDER BY 4 DESC
            LIMIT 2000;
            """;
        command.Parameters.AddWithValue("$repo", repositoryId);
        var result = new List<(string SourcePath, string TargetPath, string Kind, int RelationshipCount)>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        return result;
    }

    public async Task<IReadOnlyList<IndexJobRecord>> GetJobsAsync(long? repositoryId, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT Id,RepositoryId,Kind,Status,StartedUtc,CompletedUtc,FilesScanned,FilesChanged,FilesDeleted,Error,SourceRevision FROM IndexJobs WHERE ($repo IS NULL OR RepositoryId=$repo) ORDER BY Id DESC LIMIT 100"; command.Parameters.AddWithValue("$repo", (object?)repositoryId ?? DBNull.Value); return await ReadJobsAsync(command, cancellationToken);
    }
    public async Task<IReadOnlyList<QueryTraceRecord>> GetTracesAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT Id,RepositoryId,Tool,Query,CreatedUtc,CandidateCount,SelectedCount,EstimatedTokens,LatencyMs,DetailsJson FROM QueryTraces ORDER BY CreatedUtc DESC LIMIT $limit"; command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200)); var result = new List<QueryTraceRecord>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken); while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), ParseDate(reader.GetString(4)), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7), reader.GetInt64(8), reader.GetString(9))); return result;
    }
    public async Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "DELETE FROM Sessions WHERE ExpiresUtc <= $now; SELECT Id,RepositoryId,Task,CreatedUtc,ExpiresUtc,PinnedSymbols FROM Sessions ORDER BY ExpiresUtc DESC"; command.Parameters.AddWithValue("$now", Iso(DateTimeOffset.UtcNow)); var result = new List<SessionRecord>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken); while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), ParseDate(reader.GetString(3)), ParseDate(reader.GetString(4)), reader.IsDBNull(5) ? null : reader.GetString(5))); return result;
    }
    public async Task UpsertSessionAsync(SessionRecord session, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "INSERT INTO Sessions(Id,RepositoryId,Task,CreatedUtc,ExpiresUtc,PinnedSymbols) VALUES($id,$repo,$task,$created,$expires,$pins) ON CONFLICT(Id) DO UPDATE SET Task=excluded.Task,ExpiresUtc=excluded.ExpiresUtc,PinnedSymbols=excluded.PinnedSymbols"; command.Parameters.AddWithValue("$id", session.Id); command.Parameters.AddWithValue("$repo", session.RepositoryId); command.Parameters.AddWithValue("$task", session.Task); command.Parameters.AddWithValue("$created", Iso(session.CreatedUtc)); command.Parameters.AddWithValue("$expires", Iso(session.ExpiresUtc)); command.Parameters.AddWithValue("$pins", (object?)session.PinnedSymbols ?? DBNull.Value); await command.ExecuteNonQueryAsync(cancellationToken);
    }
    public async Task<bool> ClearSessionAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "DELETE FROM Sessions WHERE Id=$id"; command.Parameters.AddWithValue("$id", id); return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task AuditAsync(SqliteConnection connection, string action, long? repositoryId, string detail, CancellationToken cancellationToken) { var command = connection.CreateCommand(); command.CommandText = "INSERT INTO AuditEvents(OccurredUtc,Action,RepositoryId,Detail) VALUES($now,$action,$repo,$detail)"; command.Parameters.AddWithValue("$now", Iso(DateTimeOffset.UtcNow)); command.Parameters.AddWithValue("$action", action); command.Parameters.AddWithValue("$repo", (object?)repositoryId ?? DBNull.Value); command.Parameters.AddWithValue("$detail", detail); await command.ExecuteNonQueryAsync(cancellationToken); }
    private static async Task EnsureRepositoryColumnAsync(SqliteConnection connection, string name, string definition, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand(); command.CommandText = "PRAGMA table_info(Repositories);";
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase)) return;
        command = connection.CreateCommand(); command.CommandText = $"ALTER TABLE Repositories ADD COLUMN {name} {definition};";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureIndexJobsColumnAsync(SqliteConnection connection, string name, string definition, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand(); command.CommandText = "PRAGMA table_info(IndexJobs);";
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase)) return;
        command = connection.CreateCommand(); command.CommandText = $"ALTER TABLE IndexJobs ADD COLUMN {name} {definition};";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<SymbolRecord>> ReadSymbolsAsync(SqliteCommand command, CancellationToken ct) { var result = new List<SymbolRecord>(); await using var reader = await command.ExecuteReaderAsync(ct); while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetString(8))); return result; }
    private static async Task<IReadOnlyList<RelationshipRecord>> ReadRelationshipsAsync(SqliteCommand command, CancellationToken ct) { var result = new List<RelationshipRecord>(); await using var reader = await command.ExecuteReaderAsync(ct); while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6))); return result; }
    private static async Task<IReadOnlyList<IndexJobRecord>> ReadJobsAsync(SqliteCommand command, CancellationToken ct) { var result = new List<IndexJobRecord>(); await using var reader = await command.ExecuteReaderAsync(ct); while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), ParseDate(reader.GetString(4)), reader.IsDBNull(5) ? null : ParseDate(reader.GetString(5)), reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10))); return result; }
    private static RepositoryRecord ReadRepository(SqliteDataReader reader)
    {
        var sourceMode = Enum.TryParse<RepositorySourceMode>(reader.GetString(3), ignoreCase: true, out var parsed) ? parsed : RepositorySourceMode.WorkingTree;
        return new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), sourceMode, reader.IsDBNull(4) ? null : reader.GetString(4), ParseDate(reader.GetString(5)), ParseDate(reader.GetString(6)), reader.IsDBNull(7) ? null : ParseDate(reader.GetString(7)), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetInt64(9));
    }
    private static async Task<RepositoryRecord?> GetRepositoryByRootAsync(SqliteConnection connection, string root, CancellationToken ct) { var command = connection.CreateCommand(); command.CommandText = "SELECT Id,Name,RootPath,SourceMode,RequestedRevision,CreatedUtc,UpdatedUtc,LastIndexedUtc,LastIndexedRevision,IndexVersion FROM Repositories WHERE RootPath=$root"; command.Parameters.AddWithValue("$root", root); await using var reader = await command.ExecuteReaderAsync(ct); return await reader.ReadAsync(ct) ? ReadRepository(reader) : null; }
    private static async Task<RepositoryRecord?> GetRepositoryAsync(SqliteConnection connection, long id, CancellationToken ct) { var command = connection.CreateCommand(); command.CommandText = "SELECT Id,Name,RootPath,SourceMode,RequestedRevision,CreatedUtc,UpdatedUtc,LastIndexedUtc,LastIndexedRevision,IndexVersion FROM Repositories WHERE Id=$id"; command.Parameters.AddWithValue("$id", id); await using var reader = await command.ExecuteReaderAsync(ct); return await reader.ReadAsync(ct) ? ReadRepository(reader) : null; }
    private SqliteConnection Open() => new(_connectionString);
    private static string CreateConnectionString(string databasePath) { var full = Path.GetFullPath(databasePath); Directory.CreateDirectory(Path.GetDirectoryName(full) ?? throw new InvalidOperationException("Database path must include a directory.")); return new SqliteConnectionStringBuilder { DataSource = full, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private, DefaultTimeout = 5, ForeignKeys = true }.ToString(); }
    private static string NormalizeRoot(string rootPath) { var full = Path.GetFullPath(rootPath); if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Repository root does not exist: {full}"); return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
    private static string ToFtsQuery(string query) { var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(term => new string(term.Where(char.IsLetterOrDigit).ToArray())).Where(term => term.Length > 0).Take(12).ToArray(); if (terms.Length == 0) throw new ArgumentException("Query must contain at least one letter or digit.", nameof(query)); return string.Join(" AND ", terms.Select(term => $"\"{term.Replace("\"", string.Empty, StringComparison.Ordinal)}\"*")); }
    private static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
    private static byte[] SerializeVector(IReadOnlyList<float> vector)
    {
        var values = vector.ToArray(); var bytes = new byte[values.Length * sizeof(float)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length); return bytes;
    }
    private static float[] DeserializeVector(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) return [];
        var values = new float[bytes.Length / sizeof(float)]; Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length); return values;
    }
    private static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        if (left.Count == 0 || left.Count != right.Count) return 0;
        double dot = 0, leftMagnitude = 0, rightMagnitude = 0;
        for (var index = 0; index < left.Count; index++) { dot += left[index] * right[index]; leftMagnitude += left[index] * left[index]; rightMagnitude += right[index] * right[index]; }
        return leftMagnitude <= 0 || rightMagnitude <= 0 ? 0 : dot / Math.Sqrt(leftMagnitude * rightMagnitude);
    }
    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
}

public sealed record FileState(long Id, string Hash);
public sealed record IndexedRelation(string TargetName, string Kind);
public sealed record IndexedSymbol(string Name, string QualifiedName, string Kind, int Line, string? Signature, IReadOnlyList<IndexedRelation> Relationships);
public sealed record IndexedFile(string RelativePath, string Hash, DateTimeOffset LastWriteUtc, string Content, IReadOnlyList<IndexedSymbol> Symbols);
