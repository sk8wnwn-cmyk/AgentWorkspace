using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;
using Microsoft.Data.Sqlite;

namespace AgentWorkspace.Infrastructure.Persistence;

/// <summary>Worker-owned transactional persistence. All public calls are serialized by the engine.</summary>
public sealed class SqliteWorkspaceStore : IWorkspaceStore
{
    private readonly SqliteConnection _connection;
    private StateTable[]? _committedTables;
    private bool _reconcileExecutions = true;
    public long RunSerializations { get; private set; }

    public SqliteWorkspaceStore(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString());
        _connection.Open();
        using var pragma = _connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        using var version = _connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(version.ExecuteScalar()) > 1)
            throw new DomainException("SchemaTooNew", "数据版本高于当前程序，请使用更新版本打开。");
        using var schema = typeof(SqliteWorkspaceStore).Assembly.GetManifestResourceStream(
            "AgentWorkspace.Infrastructure.Persistence.Migrations.001_Initial.sql")!;
        using var reader = new StreamReader(schema);
        using var migrate = _connection.CreateCommand();
        migrate.CommandText = reader.ReadToEnd() + "\nPRAGMA user_version=1;";
        migrate.ExecuteNonQuery();
    }

    public WorkspaceState Load()
    {
        var state = new WorkspaceState
        {
            Groups = ReadTable<ChatGroup>("Groups"), Agents = ReadTable<AgentDefinition>("Agents"),
            Providers = ReadTable<ProviderConnection>("Providers"), Runs = ReadTable<CollaborationRun>("Runs"),
            Artifacts = ReadTable<ArtifactRecord>("Artifacts")
        };
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT key,value FROM Settings";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(0) == "settings") state.Settings = JsonSerializer.Deserialize<AppSettings>(reader.GetString(1), WireJson.Options)!;
            if (reader.GetString(0) == "revision") state.Revision = long.Parse(reader.GetString(1));
        }
        return state;
    }

    private List<T> ReadTable<T>(string table)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT payload FROM {table} ORDER BY rowid"; // table names are compile-time constants.
        using var reader = cmd.ExecuteReader();
        var result = new List<T>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), WireJson.Options)!);
        return result;
    }

    private StateTable ReadStateTable(string table)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT id,payload FROM {table} ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var rows = new List<KeyValuePair<string, string>>();
        while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1)));
        return new(table, rows);
    }

    private sealed record StateTable(string Name, IReadOnlyList<KeyValuePair<string, string>> Rows)
    {
        public Dictionary<string, string> ById { get; } = Rows.ToDictionary(StringComparer.Ordinal);

        public static StateTable Capture<T>(string name, IReadOnlyList<T> items, Func<T, string> id, Action<int>? onCaptured = null)
        {
            var rows = items.Select(item => new KeyValuePair<string, string>(id(item), JsonSerializer.Serialize(item, WireJson.Options))).ToArray();
            onCaptured?.Invoke(rows.Length);
            return new(name, rows);
        }
    }

    public void CommitAppend(long revision, IReadOnlyList<ChatMessage>? messages = null,
        IReadOnlyList<RunLogEntry>? logs = null, string? commandId = null)
    {
        using var transaction = _connection.BeginTransaction();
        void Execute(string sql, params (string Name, object? Value)[] args)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        Execute("INSERT INTO Settings(key,value) VALUES('revision',$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value WHERE Settings.value IS NOT excluded.value",
            ("$v", revision.ToString()));
        foreach (var message in messages ?? [])
        {
            if (message.DialogueAgentId is { } seat)
            {
                Execute("INSERT INTO DialogueMessages(id,groupId,agentId,payload) VALUES($id,$g,$a,$p)",
                    ("$id", message.Id), ("$g", message.GroupId), ("$a", seat), ("$p", JsonSerializer.Serialize(message, WireJson.Options)));
                continue;
            }
            var sql = message.Kind == MessageKind.Execution
                ? "INSERT INTO Messages(id,groupId,createdUtc,payload) VALUES($i,$g,$t,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload"
                : "INSERT OR IGNORE INTO Messages(id,groupId,createdUtc,payload) VALUES($i,$g,$t,$p)";
            Execute(sql,
                ("$i", message.Id), ("$g", message.GroupId), ("$t", message.CreatedUtc.ToString("O")), ("$p", JsonSerializer.Serialize(message, WireJson.Options)));
        }
        foreach (var entry in logs ?? [])
            Execute("INSERT OR IGNORE INTO RunLogs(id,createdUtc,payload) VALUES($i,$t,$p)",
                ("$i", entry.Id), ("$t", entry.CreatedUtc.ToString("O")), ("$p", JsonSerializer.Serialize(entry, WireJson.Options)));
        if (commandId is not null)
            Execute("INSERT INTO ProcessedCommands(id,createdUtc) VALUES($i,$t)", ("$i", commandId), ("$t", DateTimeOffset.UtcNow.ToString("O")));
        Execute("INSERT OR IGNORE INTO Events(seq,type,occurredUtc) VALUES($s,'state.changed',$t)", ("$s", revision), ("$t", DateTimeOffset.UtcNow.ToString("O")));
        if (logs is { Count: > 0 })
            Execute("DELETE FROM RunLogs WHERE rowid < (SELECT rowid FROM RunLogs ORDER BY rowid DESC LIMIT 1 OFFSET 4999)");
        transaction.Commit();
    }

    public void Commit(WorkspaceState state, IReadOnlyList<ChatMessage>? messages = null,
        IReadOnlyList<RunLogEntry>? logs = null, string? commandId = null,
        IReadOnlyList<GroupFileCleanup>? groupPurges = null, bool clearHistory = false)
    {
        StateTable[] tables =
        [
            StateTable.Capture("Groups", state.Groups, group => group.Id),
            StateTable.Capture("Agents", state.Agents, agent => agent.Id),
            StateTable.Capture("Providers", state.Providers, provider => provider.Id),
            StateTable.Capture("Runs", state.Runs, run => run.Id, count => RunSerializations += count),
            StateTable.Capture("Artifacts", state.Artifacts, artifact => artifact.Id)
        ];
        var committed = _committedTables ??= tables.Select(table => ReadStateTable(table.Name)).ToArray();
        var changedRuns = new HashSet<string>(StringComparer.Ordinal);
        bool allExecutions = _reconcileExecutions || clearHistory;
        using var transaction = _connection.BeginTransaction();
        void Execute(string sql, params (string Name, object? Value)[] args)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        void SyncTable(StateTable previous, StateTable next)
        {
            var preservedOrder = previous.Rows.Where(row => next.ById.ContainsKey(row.Key)).Select(row => row.Key)
                .Concat(next.Rows.Where(row => !previous.ById.ContainsKey(row.Key)).Select(row => row.Key));
            var sameOrder = next.Rows.Select(row => row.Key).SequenceEqual(preservedOrder, StringComparer.Ordinal);
            if (!sameOrder) Execute($"DELETE FROM {next.Name}");
            foreach (var row in previous.Rows)
            {
                if (next.ById.ContainsKey(row.Key)) continue;
                if (sameOrder) Execute($"DELETE FROM {next.Name} WHERE id=$id", ("$id", row.Key));
                if (next.Name == "Runs") changedRuns.Add(row.Key);
            }
            foreach (var row in next.Rows)
            {
                var changed = !previous.ById.TryGetValue(row.Key, out var old) || old != row.Value;
                if (!sameOrder || changed)
                    Execute($"INSERT INTO {next.Name}(id,payload) VALUES($id,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",
                        ("$id", row.Key), ("$payload", row.Value));
                if (changed && next.Name == "Runs") changedRuns.Add(row.Key);
            }
        }
        for (int i = 0; i < tables.Length; i++) SyncTable(committed[i], tables[i]);
        if (clearHistory)
            Execute("DELETE FROM Messages; DELETE FROM DialogueMessages; DELETE FROM RunLogs; DELETE FROM Outbox; DELETE FROM Executions; DELETE FROM Events;");
        foreach (var groupPurge in groupPurges ?? [])
        {
            if (!clearHistory)
            {
                var runs = JsonSerializer.Serialize(groupPurge.RunIds, WireJson.Options);
                Execute("DELETE FROM Messages WHERE groupId=$id", ("$id", groupPurge.GroupId));
                Execute("DELETE FROM DialogueMessages WHERE groupId=$id", ("$id", groupPurge.GroupId));
                Execute("DELETE FROM RunLogs WHERE json_extract(payload,'$.groupId')=$id OR json_extract(payload,'$.runId') IN (SELECT value FROM json_each($runs))",
                    ("$id", groupPurge.GroupId), ("$runs", runs));
                Execute("DELETE FROM Outbox WHERE executionId IN (SELECT id FROM Executions WHERE runId IN (SELECT value FROM json_each($runs)))", ("$runs", runs));
                Execute("DELETE FROM Executions WHERE runId IN (SELECT value FROM json_each($runs))", ("$runs", runs));
            }
            Execute("INSERT INTO GroupFileCleanup(id,payload) VALUES($id,$payload)",
                ("$id", groupPurge.GroupId), ("$payload", JsonSerializer.Serialize(groupPurge, WireJson.Options)));
        }
        const string saveSetting = "INSERT INTO Settings(key,value) VALUES($key,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value WHERE Settings.value IS NOT excluded.value";
        Execute(saveSetting, ("$key", "settings"), ("$v", JsonSerializer.Serialize(state.Settings, WireJson.Options)));
        Execute(saveSetting, ("$key", "revision"), ("$v", state.Revision.ToString()));
        foreach (var message in messages ?? [])
        {
            if (message.DialogueAgentId is { } seat)
            {
                Execute("INSERT INTO DialogueMessages(id,groupId,agentId,payload) VALUES($id,$g,$a,$p)",
                    ("$id", message.Id), ("$g", message.GroupId), ("$a", seat), ("$p", JsonSerializer.Serialize(message, WireJson.Options)));
                continue;
            }
            var sql = message.Kind == MessageKind.Execution
                ? "INSERT INTO Messages(id,groupId,createdUtc,payload) VALUES($i,$g,$t,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload"
                : "INSERT OR IGNORE INTO Messages(id,groupId,createdUtc,payload) VALUES($i,$g,$t,$p)";
            Execute(sql,
                ("$i", message.Id), ("$g", message.GroupId), ("$t", message.CreatedUtc.ToString("O")), ("$p", JsonSerializer.Serialize(message, WireJson.Options)));
        }
        foreach (var entry in logs ?? [])
            Execute("INSERT OR IGNORE INTO RunLogs(id,createdUtc,payload) VALUES($i,$t,$p)",
                ("$i", entry.Id), ("$t", entry.CreatedUtc.ToString("O")), ("$p", JsonSerializer.Serialize(entry, WireJson.Options)));
        foreach (var run in state.Runs.Where(run => allExecutions || changedRuns.Contains(run.Id)))
        foreach (var task in run.Tasks.Where(t => t.ExecutionId is not null && t.Status is not (WorkStatus.Pending or WorkStatus.Ready)))
        {
            var dispatchKey = RunRules.DispatchKey(run.Id, task.Id, task.AgentId, task.InputRevision, task.Attempt);
            Execute("""
                INSERT INTO Executions(id,dispatchKey,runId,taskId,agentId,status) VALUES($i,$k,$r,$t,$a,$s)
                ON CONFLICT(id) DO UPDATE SET status=excluded.status WHERE Executions.status IS NOT excluded.status
                """,
                ("$i", task.ExecutionId), ("$k", dispatchKey), ("$r", run.Id), ("$t", task.Id), ("$a", task.AgentId), ("$s", task.Status.ToString()));
            Execute("""
                INSERT INTO Outbox(executionId,state,updatedUtc) VALUES($i,$s,$t)
                ON CONFLICT(executionId) DO UPDATE SET state=excluded.state,updatedUtc=excluded.updatedUtc
                WHERE Outbox.state IS NOT excluded.state
                """, ("$i", task.ExecutionId), ("$s", task.Status.ToString()), ("$t", DateTimeOffset.UtcNow.ToString("O")));
        }
        if (allExecutions || changedRuns.Count > 0)
        {
            var affected = allExecutions ? "" : "AND runId IN (SELECT value FROM json_each($changed))";
            (string Name, object? Value)[] filter = allExecutions ? [] : [("$changed", JsonSerializer.Serialize(changedRuns, WireJson.Options))];
            Execute($"""
                UPDATE Executions SET status='Interrupted' WHERE status='Running' {affected} AND NOT EXISTS
                (SELECT 1 FROM Runs r,json_each(r.payload,'$.tasks') t WHERE r.id=Executions.runId
                 AND json_extract(t.value,'$.status')='Running' AND json_extract(t.value,'$.executionId')=Executions.id)
                """, filter);
            Execute($"""
                UPDATE Outbox SET state=(SELECT status FROM Executions WHERE id=Outbox.executionId), updatedUtc=$now
                WHERE state='Running' AND executionId IN (SELECT id FROM Executions WHERE status IS NOT 'Running' {affected})
                """, [.. filter, ("$now", DateTimeOffset.UtcNow.ToString("O"))]);
        }
        if (commandId is not null)
            Execute("INSERT INTO ProcessedCommands(id,createdUtc) VALUES($i,$t)", ("$i", commandId), ("$t", DateTimeOffset.UtcNow.ToString("O")));
        Execute("INSERT OR IGNORE INTO Events(seq,type,occurredUtc) VALUES($s,'state.changed',$t)", ("$s", state.Revision), ("$t", DateTimeOffset.UtcNow.ToString("O")));
        if (_reconcileExecutions || logs is { Count: > 0 })
            Execute("DELETE FROM RunLogs WHERE rowid < (SELECT rowid FROM RunLogs ORDER BY rowid DESC LIMIT 1 OFFSET 4999)");
        transaction.Commit();
        _committedTables = tables;
        _reconcileExecutions = false;
    }

    public List<GroupFileCleanup> ReadGroupFileCleanup() => ReadTable<GroupFileCleanup>("GroupFileCleanup");

    public bool TryCompact()
    {
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "VACUUM";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            return Convert.ToInt32(command.ExecuteScalar()) == 0;
        }
        catch (SqliteException) { return false; }
    }

    public int CountGroupFileCleanup()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM GroupFileCleanup";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void CompleteGroupFileCleanup(string groupId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM GroupFileCleanup WHERE id=$id";
        command.Parameters.AddWithValue("$id", groupId);
        command.ExecuteNonQuery();
    }

    public bool WasProcessed(string commandId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM ProcessedCommands WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", commandId);
        return cmd.ExecuteScalar() is not null;
    }

    public List<ChatMessage> ReadMessages(string groupId, string? beforeId = null, int count = 50, string? search = null)
        => ReadPage(groupId, beforeId, count, search, null);

    public ChatMessage? ReadMessage(string groupId, string id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT payload FROM Messages WHERE id=$id AND groupId=$group";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$group", groupId);
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ChatMessage>(json, WireJson.Options) : null;
    }

    public List<ChatMessage> ReadDialogue(DialogueQuery query, int count = 24)
        => ReadPage(query.GroupId, query.BeforeMessageId, count, null, query.AgentId);

    public List<PlanResultReference> ReadPlanResults(string groupId, string runId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT id, json_extract(payload,'$.taskId'), json_extract(payload,'$.senderName'),
                   json_extract(payload,'$.artifactId'), json_extract(payload,'$.planRevision')
            FROM Messages
            WHERE groupId=$group AND json_extract(payload,'$.runId')=$run
              AND json_extract(payload,'$.kind')='Agent' AND json_extract(payload,'$.taskId') IS NOT NULL
              AND json_extract(payload,'$.artifactId') IS NOT NULL
            ORDER BY rowid
            """;
        command.Parameters.AddWithValue("$group", groupId);
        command.Parameters.AddWithValue("$run", runId);
        using var reader = command.ExecuteReader();
        var results = new List<PlanResultReference>();
        while (reader.Read())
            results.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2),
                reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt32(4)));
        return results;
    }

    public List<ChatMessage> SearchWorkspaceMessages(IReadOnlyList<string> groupIds, string search)
    {
        if (groupIds.Count == 0) return [];
        using var cmd = _connection.CreateCommand();
        var parameters = new string[groupIds.Count];
        for (int i = 0; i < groupIds.Count; i++)
        {
            parameters[i] = "$group" + i;
            cmd.Parameters.AddWithValue(parameters[i], groupIds[i]);
        }
        cmd.CommandText = $"SELECT payload FROM Messages WHERE groupId IN ({string.Join(", ", parameters)}) {MessageSearchFilter} ORDER BY rowid DESC LIMIT 50";
        cmd.Parameters.AddWithValue("$search", search);
        return ReadMessageRows(cmd);
    }

    private const string MessageSearchFilter = """
        AND (instr(lower(json_extract(payload,'$.content')),lower($search))>0
             OR instr(lower(COALESCE(json_extract(payload,'$.activity'),'')),lower($search))>0)
        """;

    private List<ChatMessage> ReadPage(string groupId, string? beforeId, int count, string? search, string? seat)
    {
        using var cmd = _connection.CreateCommand();
        var table = seat is null ? "Messages" : "DialogueMessages";
        var scope = seat is null ? "groupId=$group" : "groupId=$group AND agentId=$seat";
        var cursor = beforeId is null ? "" : $"AND rowid < (SELECT rowid FROM {table} WHERE id=$before AND {scope})";
        bool searchContent = seat is null && !string.IsNullOrWhiteSpace(search);
        var match = searchContent ? MessageSearchFilter : "";
        cmd.CommandText = $"SELECT payload FROM {table} WHERE {scope} {cursor} {match} ORDER BY rowid DESC LIMIT $count";
        if (seat is not null) cmd.Parameters.AddWithValue("$seat", seat);
        cmd.Parameters.AddWithValue("$group", groupId);
        if (beforeId is not null) cmd.Parameters.AddWithValue("$before", beforeId);
        if (searchContent) cmd.Parameters.AddWithValue("$search", search!);
        cmd.Parameters.AddWithValue("$count", Math.Clamp(count, 1, 100));
        var rows = ReadMessageRows(cmd);
        rows.Reverse();
        return rows;
    }

    private static List<ChatMessage> ReadMessageRows(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var rows = new List<ChatMessage>();
        var bytes = 0;
        while (reader.Read())
        {
            var json = reader.GetString(0);
            bytes += Encoding.UTF8.GetByteCount(json);
            if (bytes > 450_000 && rows.Count > 0) break;
            rows.Add(JsonSerializer.Deserialize<ChatMessage>(json, WireJson.Options)!);
        }
        return rows;
    }

    public List<RunLogEntry> ReadActivity(ActivityQuery query)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT payload FROM RunLogs
            WHERE rowid > COALESCE((SELECT rowid FROM RunLogs WHERE id=$after),0)
              AND json_extract(payload,'$.runId')=$run
            ORDER BY rowid LIMIT 80
            """;
        cmd.Parameters.AddWithValue("$after", query.AfterId ?? "");
        cmd.Parameters.AddWithValue("$run", query.RunId);
        return ReadLogRows(cmd);
    }
    public List<RunLogEntry> ReadLogs(int count = 100)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT payload FROM RunLogs ORDER BY rowid DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", Math.Clamp(count, 1, 300));
        return ReadLogRows(cmd);
    }
    private static List<RunLogEntry> ReadLogRows(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var result = new List<RunLogEntry>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<RunLogEntry>(reader.GetString(0), WireJson.Options)!);
        return result;
    }

    public bool TryClaimExecution(string key, string executionId, string runId, string taskId, string agentId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO Executions(id,dispatchKey,runId,taskId,agentId,status) VALUES($i,$k,$r,$t,$a,'Ready')";
        cmd.Parameters.AddWithValue("$i", executionId); cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$r", runId); cmd.Parameters.AddWithValue("$t", taskId); cmd.Parameters.AddWithValue("$a", agentId);
        var claimed = cmd.ExecuteNonQuery() == 1;
        _reconcileExecutions |= claimed;
        return claimed;
    }
    public void FinishExecution(string executionId, string status)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE Executions SET status=$s WHERE id=$id";
        cmd.Parameters.AddWithValue("$s", status); cmd.Parameters.AddWithValue("$id", executionId);
        _reconcileExecutions |= cmd.ExecuteNonQuery() > 0;
    }
    public void Backup(string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString());
        target.Open();
        _connection.BackupDatabase(target);
    }
    public void Dispose() => _connection.Dispose();
}
