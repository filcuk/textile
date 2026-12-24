using Microsoft.Data.Sqlite;

namespace Textile.Core;

public sealed record Workspace(string Id, string DisplayName, string Description, string Type, string? CapacityId);

public sealed record Item(
    string Id, string WorkspaceId, string Type, string DisplayName, string Description, string? LogicalId);

/// <summary>
/// The single state store behind both APIs. One connection guarded by a lock: load is a single
/// developer or test run, and an in-memory database only lives as long as its connection.
/// </summary>
public sealed class Store : IDisposable
{
    private const int SchemaVersion = 1;
    private const int PrimaryKeyViolation = 1555;
    private const int UniqueViolation = 2067;

    private const string Schema = """
        CREATE TABLE workspaces (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL,
            display_name TEXT NOT NULL COLLATE NOCASE,
            description  TEXT NOT NULL,
            type         TEXT NOT NULL,
            capacity_id  TEXT
        );
        CREATE UNIQUE INDEX workspaces_id ON workspaces (id);
        CREATE UNIQUE INDEX workspaces_name ON workspaces (display_name);
        CREATE TABLE items (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL,
            workspace_id TEXT NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
            type         TEXT NOT NULL,
            display_name TEXT NOT NULL COLLATE NOCASE,
            description  TEXT NOT NULL,
            logical_id   TEXT
        );
        CREATE UNIQUE INDEX items_id ON items (id);
        CREATE UNIQUE INDEX items_name ON items (workspace_id, type, display_name);
        """;

    private const string WorkspaceColumns = "seq, id, display_name, description, type, capacity_id";
    private const string ItemColumns = "seq, id, workspace_id, type, display_name, description, logical_id";

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private SqliteTransaction? _transaction;

    public Store(string? path)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path ?? ":memory:",
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        try
        {
            _connection.Open();
            var version = (long)Scalar("PRAGMA user_version")!;
            if (version == 0 && (long)Scalar("SELECT count(*) FROM sqlite_master")! == 0)
            {
                InTransaction(() =>
                {
                    Execute(Schema);
                    Execute($"PRAGMA user_version = {SchemaVersion}");
                });
            }
            else if (version != SchemaVersion)
            {
                throw new InvalidDataException(
                    $"'{path}' was not created by this version of textile. Use a new file for --data.");
            }
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return (long)Scalar("SELECT count(*) FROM workspaces")! == 0;
            }
        }
    }

    /// <summary>Runs several store calls atomically.</summary>
    public void InTransaction(Action action)
    {
        lock (_gate)
        {
            if (_transaction is not null)
            {
                action();
                return;
            }

            using var transaction = _connection.BeginTransaction();
            _transaction = transaction;
            try
            {
                action();
                transaction.Commit();
            }
            finally
            {
                _transaction = null;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Execute("DELETE FROM workspaces");
        }
    }

    public Page<Workspace> ListWorkspaces(long after, int limit) => ReadPage(
        $"SELECT {WorkspaceColumns} FROM workspaces WHERE seq > $after ORDER BY seq LIMIT $limit",
        limit, ReadWorkspace, ("$after", after), ("$limit", limit + 1L));

    public Workspace GetWorkspace(string id)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {WorkspaceColumns} FROM workspaces WHERE id = $id", ReadWorkspace, ("$id", id))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("WorkspaceNotFound", $"Workspace {id} was not found.");
        }
    }

    public void AddWorkspace(Workspace workspace) => Write(
        "INSERT INTO workspaces (id, display_name, description, type, capacity_id) VALUES ($id, $name, $description, $type, $capacity)",
        WorkspaceNameTaken(workspace.DisplayName),
        ("$id", workspace.Id), ("$name", workspace.DisplayName), ("$description", workspace.Description),
        ("$type", workspace.Type), ("$capacity", workspace.CapacityId));

    public Workspace UpdateWorkspace(string id, string? displayName, string? description)
    {
        lock (_gate)
        {
            var current = GetWorkspace(id);
            var updated = current with
            {
                DisplayName = displayName ?? current.DisplayName,
                Description = description ?? current.Description,
            };
            Write("UPDATE workspaces SET display_name = $name, description = $description WHERE id = $id",
                WorkspaceNameTaken(updated.DisplayName),
                ("$id", id), ("$name", updated.DisplayName), ("$description", updated.Description));
            return updated;
        }
    }

    public void DeleteWorkspace(string id)
    {
        lock (_gate)
        {
            GetWorkspace(id);
            Execute("DELETE FROM workspaces WHERE id = $id", ("$id", id));
        }
    }

    public Page<Item> ListItems(string workspaceId, string? type, long after, int limit)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadPage(
                $"SELECT {ItemColumns} FROM items WHERE workspace_id = $workspace AND ($type IS NULL OR type = $type) AND seq > $after ORDER BY seq LIMIT $limit",
                limit, ReadItem, ("$workspace", workspaceId), ("$type", type), ("$after", after), ("$limit", limit + 1L));
        }
    }

    /// <summary>Finds an item; a type mismatch counts as not found, as typed URLs require.</summary>
    public Item GetItem(string workspaceId, string id, string? type = null)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadAll(
                    $"SELECT {ItemColumns} FROM items WHERE workspace_id = $workspace AND id = $id AND ($type IS NULL OR type = $type)",
                    ReadItem, ("$workspace", workspaceId), ("$id", id), ("$type", type))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("ItemNotFound", $"The requested item {id} was not found.");
        }
    }

    public void AddItem(Item item)
    {
        lock (_gate)
        {
            GetWorkspace(item.WorkspaceId);
            Write(
                "INSERT INTO items (id, workspace_id, type, display_name, description, logical_id) VALUES ($id, $workspace, $type, $name, $description, $logical)",
                ItemNameTaken(item.DisplayName),
                ("$id", item.Id), ("$workspace", item.WorkspaceId), ("$type", item.Type), ("$name", item.DisplayName),
                ("$description", item.Description), ("$logical", item.LogicalId));
        }
    }

    public Item UpdateItem(string workspaceId, string id, string? type, string? displayName, string? description)
    {
        lock (_gate)
        {
            var current = GetItem(workspaceId, id, type);
            var updated = current with
            {
                DisplayName = displayName ?? current.DisplayName,
                Description = description ?? current.Description,
            };
            Write("UPDATE items SET display_name = $name, description = $description WHERE id = $id",
                ItemNameTaken(updated.DisplayName),
                ("$id", id), ("$name", updated.DisplayName), ("$description", updated.Description));
            return updated;
        }
    }

    public void DeleteItem(string workspaceId, string id, string? type)
    {
        lock (_gate)
        {
            GetItem(workspaceId, id, type);
            Execute("DELETE FROM items WHERE id = $id", ("$id", id));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }
    }

    private static ApiException WorkspaceNameTaken(string name) =>
        ApiException.Conflict("WorkspaceNameAlreadyExists", $"A workspace named '{name}' already exists.");

    private static ApiException ItemNameTaken(string name) =>
        ApiException.Conflict("ItemDisplayNameAlreadyInUse", $"Item display name '{name}' is already used.");

    private static Workspace ReadWorkspace(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5));

    private static Item ReadItem(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5),
        row.IsDBNull(6) ? null : row.GetString(6));

    private void Write(string sql, ApiException nameTaken, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        lock (_gate)
        {
            try
            {
                Execute(sql, parameters);
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode is UniqueViolation or PrimaryKeyViolation)
            {
                throw error.Message.Contains("display_name", StringComparison.Ordinal)
                    ? nameTaken
                    : ApiException.Conflict("IdAlreadyInUse", "The ID is already in use.");
            }
        }
    }

    private Page<T> ReadPage<T>(
        string sql, int limit, Func<SqliteDataReader, T> read, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        lock (_gate)
        {
            // One extra row is requested to learn whether another page exists.
            var rows = ReadAll(sql, read, parameters);
            return rows.Count > limit
                ? new Page<T>([.. rows.Take(limit).Select(row => row.Value)], rows[limit - 1].Seq)
                : new Page<T>([.. rows.Select(row => row.Value)], null);
        }
    }

    private List<(long Seq, T Value)> ReadAll<T>(
        string sql, Func<SqliteDataReader, T> read, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<(long, T)>();
        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), read(reader)));
        }

        return rows;
    }

    private object? Scalar(string sql)
    {
        using var command = Command(sql);
        return command.ExecuteScalar();
    }

    private void Execute(string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
