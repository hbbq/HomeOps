using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexSqliteReader : ICodexSqliteReader
{
    private const int MaxRecent = 512;
    private const int MaxThreads = 1024;
    private static readonly Lazy<bool> NativeProvider = new(() =>
    {
        SQLitePCL.Batteries_V2.Init();
        return true;
    });

    public CodexSqliteBatch Read(string home, DateTimeOffset cutoff, IReadOnlySet<string> daemonIds, CancellationToken token)
    {
        if (!CodexLocalPath.IsDirectory(home))
            return new([], false, "stateUnavailable", false);

        var rows = new Dictionary<string, CodexThreadRecord>(StringComparer.OrdinalIgnoreCase);
        var complete = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            using var state = Open(Path.Combine(home, "state_5.sqlite"));
            if (state is null)
                return new([], false, "stateUnavailable", false);

            using var interrupt = deadline.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(state.Handle));
            var schema = StateSchema.Find(state);
            if (schema is null)
                return new([], false, "stateSchemaUnsupported", false);

            complete = schema.HasEdges;
            var known = daemonIds.Where(ValidId).Take(MaxThreads + 1).ToArray();
            if (known.Length > MaxThreads)
                complete = false;
            Add(schema.ByIds(state, known.Take(MaxThreads), deadline.Token));
            if (rows.Count != Math.Min(known.Length, MaxThreads))
                complete = false;

            var recent = schema.Recent(state, cutoff, deadline.Token);
            if (recent.Count > MaxRecent)
                complete = false;
            Add(recent.Take(MaxRecent));

            // First find the roots for both recent and still-loaded threads, including older parents.
            var seenParents = new HashSet<string>(rows.Keys, StringComparer.OrdinalIgnoreCase);
            for (var depth = 0; depth < 32; depth++)
            {
                var parents = rows.Values.Select(row => row.ParentId).OfType<string>()
                    .Where(seenParents.Add).Take(MaxThreads + 1).ToArray();
                if (parents.Length == 0)
                    break;
                Add(schema.ByIds(state, parents.Take(MaxThreads), deadline.Token));
                if (depth == 31 || parents.Length > MaxThreads)
                    complete = false;
            }

            // A recent session may have children created long before the cutoff.
            if (schema.HasEdges)
            {
                using var descendants = Command(state, """
                    WITH RECURSIVE tree(id) AS (
                        SELECT value FROM json_each($roots)
                        UNION
                        SELECT e.child_thread_id FROM tree JOIN thread_spawn_edges AS e ON e.parent_thread_id = tree.id
                        LIMIT $limit
                    )
                    SELECT id FROM tree
                    """);
                descendants.Parameters.AddWithValue("$roots", JsonSerializer.Serialize(rows.Keys));
                descendants.Parameters.AddWithValue("$limit", MaxThreads + 1);
                var children = new List<string>();
                using (var reader = descendants.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        if (Text(reader, 0) is { } id && !rows.ContainsKey(id) && ValidId(id))
                            children.Add(id);
                    }
                }
                if (children.Count + rows.Count > MaxThreads)
                    complete = false;
                Add(schema.ByIds(state, children.Take(MaxThreads - rows.Count), deadline.Token));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new([.. rows.Values], false, "stateTimeout", false);
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            return new([.. rows.Values], false, ErrorCode(exception, "state"), false);
        }

        foreach (var row in rows.Values)
        {
            if (row.ParentId is { } parent && !rows.ContainsKey(parent))
                complete = false;
        }

        try
        {
            using var history = Open(Path.Combine(home, "thread_history_1.sqlite"));
            if (history is null)
                return new([.. rows.Values], complete, "turnHistoryUnavailable", false);

            using var interrupt = deadline.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(history.Handle));
            var columns = Columns(history, "thread_turns");
            if (!columns.IsSupersetOf(["thread_id", "turn_id", "status", "rollout_ordinal"]))
                return new([.. rows.Values], complete, "turnHistorySchemaUnsupported", false);

            string Column(string name) => columns.Contains(name) ? "t." + name : "NULL";
            using var command = Command(history, $"""
                SELECT t.thread_id, t.turn_id, t.status, {Column("started_at")}, {Column("completed_at")}, {Column("duration_ms")}
                FROM json_each($ids) AS ids
                JOIN thread_turns AS t ON t.thread_id = ids.value AND t.turn_id = (
                    SELECT turn_id FROM thread_turns WHERE thread_id = ids.value ORDER BY rollout_ordinal DESC LIMIT 1
                )
                """);
            command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(rows.Keys));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (Text(reader, 0) is { } id && rows.TryGetValue(id, out var row))
                {
                    var turn = new CodexTurn(Text(reader, 1, 128), Outcome(Text(reader, 2, 32)),
                        Stamp(Number(reader, 3), false), Stamp(Number(reader, 4), false), Nonnegative(Number(reader, 5)));
                    rows[id] = row with { Turn = turn };
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new([.. rows.Values], complete, "turnHistoryTimeout", false);
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            return new([.. rows.Values], complete, ErrorCode(exception, "turnHistory"), false);
        }
        return new([.. rows.Values], complete);

        void Add(IEnumerable<CodexThreadRecord> discovered)
        {
            foreach (var row in discovered)
            {
                if (rows.Count < MaxThreads)
                    rows.TryAdd(row.Id, row);
                else if (!rows.ContainsKey(row.Id))
                    complete = false;
            }
        }
    }

    private static SqliteConnection? Open(string path)
    {
        // A live WAL must already have both sidecars. Do not initialize a WAL index.
        if (!RegularFile(path) || !RegularFile(path + "-wal") || !RegularFile(path + "-shm"))
            return null;

        _ = NativeProvider.Value;
        var source = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?mode=ro&readonly_shm=1";
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ConnectionString);
        try
        {
            connection.Open();
            using var command = Command(connection, """
                PRAGMA query_only=ON;
                PRAGMA trusted_schema=OFF;
                PRAGMA temp_store=MEMORY;
                PRAGMA cache_size=-1024;
                """);
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static bool RegularFile(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        using var command = Command(connection, "SELECT name FROM pragma_table_info($table)");
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            columns.Add(reader.GetString(0));
        return columns;
    }

    private static bool IsReadFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or
        SqliteException or DllNotFoundException or TypeInitializationException or BadImageFormatException;

    private static string ErrorCode(Exception exception, string prefix) => exception switch
    {
        SqliteException { SqliteErrorCode: 5 or 6 } => prefix + "Busy",
        SqliteException { SqliteErrorCode: 9 } => prefix + "Timeout",
        _ => prefix + "Unavailable"
    };

    private static bool ValidId(string id) => Guid.TryParseExact(id, "D", out _);

    private static string? Text(SqliteDataReader reader, int ordinal, int maxLength = 4096) =>
        reader.GetValue(ordinal) is string s && s.Length <= maxLength ? s : null;

    private static long? Number(SqliteDataReader reader, int ordinal) =>
        reader.GetValue(ordinal) is long number ? number : null;

    private static long? Nonnegative(long? value) => value >= 0 ? value : null;

    private static DateTimeOffset? Stamp(long? value, bool milliseconds)
    {
        if (value is not > 0)
            return null;
        if (milliseconds)
            return value <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null;
        return value <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(value.Value) : null;
    }

    private static string Outcome(string? status) => status switch
    {
        "inProgress" or "in_progress" => "inProgress",
        "completed" => "completed",
        "failed" => "failed",
        "interrupted" or "aborted" => "interrupted",
        _ => "unknown"
    };

    private sealed class StateSchema(HashSet<string> columns, bool hasEdges, bool hasProjects)
    {
        public bool HasEdges => hasEdges;

        public static StateSchema? Find(SqliteConnection connection)
        {
            var threads = Columns(connection, "threads");
            if (!threads.IsSupersetOf(["id", "rollout_path", "source"]) ||
                !(threads.Contains("updated_at_ms") || threads.Contains("updated_at")))
                return null;
            return new(threads,
                Columns(connection, "thread_spawn_edges").IsSupersetOf(["parent_thread_id", "child_thread_id"]),
                threads.Contains("project_id") && Columns(connection, "projects").IsSupersetOf(["id", "name"]));
        }

        private string Column(string name) => columns.Contains(name) ? "t." + name : "NULL";

        private string Bounded(string name, int maximum) => columns.Contains(name)
            ? $"CASE WHEN length(t.{name}) <= {maximum} THEN t.{name} END"
            : "NULL";

        // In the current schema preview is what the CLI displays for unnamed threads.
        // On legacy schemas title held that preview. Only return a bounded portion of either.
        private string Preview => columns.Contains("preview")
            ? "substr(t.preview, 1, 1024)"
            : columns.Contains("title") ? "substr(t.title, 1, 1024)" : "NULL";

        private string Updated => columns.Contains("updated_at_ms") ? "t.updated_at_ms" : "t.updated_at";

        private string Select => $"""
            SELECT t.id, {Bounded("rollout_path", 8192)}, {Bounded("cwd", 8192)}, {Bounded("source", 4096)},
              {Bounded("agent_path", 2048)}, {Bounded("agent_nickname", 128)}, {Bounded("agent_role", 128)},
              {Bounded("model", 128)}, {Bounded("reasoning_effort", 32)}, {Column("created_at_ms")}, {Column("created_at")},
              {Column("updated_at_ms")}, {Column("updated_at")}, {Column("tokens_used")},
              {(hasEdges ? "e.parent_thread_id" : "NULL")}, {Bounded("attached_thread_parent_id", 64)},
              {(hasProjects ? "CASE WHEN length(p.name) <= 128 THEN p.name END" : "NULL")}, {Bounded("thread_source", 64)},
              {Bounded("name", 2048)}, {Preview}
            FROM threads AS t
            {(hasEdges ? "LEFT JOIN thread_spawn_edges AS e ON e.child_thread_id=t.id" : "")}
            {(hasProjects ? "LEFT JOIN projects AS p ON p.id=t.project_id" : "")}
            """;

        public List<CodexThreadRecord> Recent(SqliteConnection connection, DateTimeOffset cutoff, CancellationToken token)
        {
            var hasMilliseconds = columns.Contains("updated_at_ms");
            var hasFallback = hasMilliseconds && columns.Contains("updated_at");
            var filter = hasFallback
                ? $"{Updated} >= $cutoff OR ({Updated} IS NULL AND t.updated_at >= $seconds)"
                : $"{Updated} >= $cutoff";
            var order = hasFallback ? $"coalesce({Updated}, t.updated_at * 1000)" : Updated;

            using var command = Command(connection, $"{Select} WHERE {filter} ORDER BY {order} DESC LIMIT $limit");
            command.Parameters.AddWithValue("$cutoff", hasMilliseconds ? cutoff.ToUnixTimeMilliseconds() : cutoff.ToUnixTimeSeconds());
            if (hasFallback)
                command.Parameters.AddWithValue("$seconds", cutoff.ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$limit", MaxRecent + 1);
            return ReadRows(command, token);
        }

        public List<CodexThreadRecord> ByIds(SqliteConnection connection, IEnumerable<string> ids, CancellationToken token)
        {
            using var command = Command(connection, $"{Select} WHERE t.id IN (SELECT value FROM json_each($ids))");
            command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
            return ReadRows(command, token);
        }

        private static List<CodexThreadRecord> ReadRows(SqliteCommand command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var reader = command.ExecuteReader();
            var result = new List<CodexThreadRecord>();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (Text(reader, 0, 64) is not { } id || !ValidId(id))
                    continue;

                var (sourceRelation, sourceParent) = Source(Text(reader, 3));
                var edge = Text(reader, 14, 64);
                var attached = Text(reader, 15, 64);
                var agentPath = Text(reader, 4, 4096);
                var threadSource = Text(reader, 17, 64);
                var isSubagent = edge is not null || sourceRelation == "subagent" || threadSource == "subagent" ||
                    agentPath?.StartsWith("/root/", StringComparison.Ordinal) == true;
                var parent = edge ?? sourceParent ?? attached;
                if (parent == id || parent is not null && !ValidId(parent))
                    parent = null;
                var relation = isSubagent ? "subagent" : attached is not null || sourceRelation == "fork" ? "fork" : sourceRelation;
                result.Add(new(id, parent, relation, Text(reader, 1, 8192), Text(reader, 2, 8192), Text(reader, 16, 128),
                    agentPath, Text(reader, 5, 128), Text(reader, 6, 128), Text(reader, 7, 128), Text(reader, 8, 32),
                    Stamp(Number(reader, 9), true) ?? Stamp(Number(reader, 10), false),
                    Stamp(Number(reader, 11), true) ?? Stamp(Number(reader, 12), false),
                    Nonnegative(Number(reader, 13)), null, Text(reader, 18, 4096), Text(reader, 19, 2048)));
            }
            return result;
        }

        private static (string Relation, string? Parent) Source(string? source)
        {
            if (string.IsNullOrEmpty(source))
                return ("unknown", null);
            if (source[0] != '{')
            {
                return source.Trim('"') switch
                {
                    "subagent" => ("subagent", null),
                    "cli" or "vscode" or "exec" or "app_server" or "appServer" or "mcp" or "tui" => ("root", null),
                    _ => ("unknown", null)
                };
            }

            try
            {
                using var document = JsonDocument.Parse(source);
                var value = document.RootElement;
                if (value.TryGetProperty("subagent", out var subagent))
                {
                    var parent = subagent.ValueKind == JsonValueKind.Object &&
                        subagent.TryGetProperty("thread_spawn", out var spawn) ? Parent(spawn) : null;
                    return ("subagent", parent);
                }
                if (value.TryGetProperty("fork", out var fork))
                    return ("fork", Parent(fork));
            }
            catch (JsonException)
            {
                // Source metadata can be absent or from an unsupported version.
            }
            return ("unknown", null);
        }

        private static string? Parent(JsonElement details) =>
            details.ValueKind == JsonValueKind.Object && details.TryGetProperty("parent_thread_id", out var parent) &&
            parent.ValueKind == JsonValueKind.String ? parent.GetString() : null;
    }
}
