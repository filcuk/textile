using Microsoft.Data.Sqlite;

namespace Textile.Core;

public sealed record Workspace(string Id, string DisplayName, string Description, string Type, string? CapacityId);

public sealed record Item(
    string Id, string WorkspaceId, string Type, string DisplayName, string Description, string? LogicalId,
    string? SemanticModelId = null, string? FolderId = null)
{
    /// <summary>The item this one belongs to, such as the lakehouse of a SQL endpoint.</summary>
    public string? ParentId { get; init; }
}

/// <summary>
/// The single state store behind both APIs. One connection guarded by a lock: load is a single
/// developer or test run, and an in-memory database only lives as long as its connection.
/// </summary>
public sealed partial class Store : IDisposable
{
    private const int SchemaVersion = 14;
    private const int PrimaryKeyViolation = 1555;
    private const int UniqueViolation = 2067;

    private const string Schema = """
        CREATE TABLE capacities (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL UNIQUE,
            display_name TEXT NOT NULL,
            sku          TEXT NOT NULL,
            region       TEXT NOT NULL,
            state        TEXT NOT NULL
        );
        CREATE TABLE workspaces (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL,
            display_name TEXT NOT NULL COLLATE NOCASE,
            description  TEXT NOT NULL,
            type         TEXT NOT NULL,
            capacity_id  TEXT REFERENCES capacities (id)
        );
        CREATE UNIQUE INDEX workspaces_id ON workspaces (id);
        CREATE UNIQUE INDEX workspaces_name ON workspaces (display_name);
        CREATE TABLE workspace_roles (
            seq            INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id   TEXT NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
            principal_id   TEXT NOT NULL,
            principal_type TEXT NOT NULL,
            role           TEXT NOT NULL,
            name           TEXT,
            user_name      TEXT,
            group_type     TEXT,
            UNIQUE (workspace_id, principal_id)
        );
        CREATE TABLE folders (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL UNIQUE,
            workspace_id TEXT NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
            parent_id    TEXT REFERENCES folders (id),
            display_name TEXT NOT NULL COLLATE NOCASE
        );
        CREATE UNIQUE INDEX folders_display_name ON folders (workspace_id, ifnull(parent_id, ''), display_name);
        CREATE TABLE items (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL,
            workspace_id TEXT NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
            type         TEXT NOT NULL,
            display_name TEXT NOT NULL COLLATE NOCASE,
            description  TEXT NOT NULL,
            logical_id   TEXT,
            -- Deleting a semantic model also deletes the reports bound to it.
            semantic_model_id TEXT REFERENCES items (id) ON DELETE CASCADE,
            definition_format TEXT,
            folder_id TEXT REFERENCES folders (id),
            parent_id TEXT REFERENCES items (id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX items_id ON items (id);
        CREATE UNIQUE INDEX items_name ON items (workspace_id, type, display_name);
        CREATE INDEX items_model ON items (semantic_model_id);
        CREATE INDEX items_folder ON items (folder_id);
        CREATE INDEX items_parent ON items (parent_id);
        CREATE TABLE definition_parts (
            seq     INTEGER PRIMARY KEY AUTOINCREMENT,
            item_id TEXT NOT NULL REFERENCES items (id) ON DELETE CASCADE,
            path    TEXT NOT NULL,
            content BLOB NOT NULL
        );
        CREATE INDEX definition_parts_item ON definition_parts (item_id);
        CREATE TABLE operations (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL UNIQUE,
            kind         TEXT NOT NULL,
            workspace_id TEXT NOT NULL,
            item_id      TEXT NOT NULL,
            format       TEXT,
            created_at   INTEGER NOT NULL,
            completes_at INTEGER NOT NULL,
            failure_code    TEXT,
            failure_message TEXT
        );
        CREATE TABLE jobs (
            seq              INTEGER PRIMARY KEY AUTOINCREMENT,
            id               TEXT NOT NULL UNIQUE,
            item_id          TEXT NOT NULL REFERENCES items (id) ON DELETE CASCADE,
            type             TEXT NOT NULL,
            root_activity_id TEXT NOT NULL,
            outcome          TEXT NOT NULL,
            started_at       INTEGER NOT NULL,
            ends_at          INTEGER NOT NULL,
            failure_code     TEXT,
            failure_message  TEXT,
            scheduled        INTEGER NOT NULL,
            compute          TEXT,
            request          TEXT
        );
        CREATE INDEX jobs_item ON jobs (item_id);
        CREATE TABLE schedules (
            seq            INTEGER PRIMARY KEY AUTOINCREMENT,
            id             TEXT NOT NULL UNIQUE,
            item_id        TEXT NOT NULL REFERENCES items (id) ON DELETE CASCADE,
            type           TEXT NOT NULL,
            enabled        INTEGER NOT NULL,
            configuration  TEXT NOT NULL,
            execution_data TEXT,
            created_at     INTEGER NOT NULL,
            checked_until  INTEGER NOT NULL
        );
        CREATE INDEX schedules_item ON schedules (item_id);
        CREATE TABLE activity_runs (
            seq       INTEGER PRIMARY KEY AUTOINCREMENT,
            id        TEXT NOT NULL UNIQUE,
            job_id    TEXT NOT NULL REFERENCES jobs (id) ON DELETE CASCADE,
            name      TEXT NOT NULL,
            type      TEXT NOT NULL,
            starts_at INTEGER NOT NULL,
            ends_at   INTEGER NOT NULL
        );
        CREATE INDEX activity_runs_job ON activity_runs (job_id);
        CREATE TABLE roles (
            seq         INTEGER PRIMARY KEY AUTOINCREMENT,
            item_id     TEXT NOT NULL REFERENCES items (id) ON DELETE CASCADE,
            name        TEXT NOT NULL COLLATE NOCASE,
            description TEXT NOT NULL,
            permission  TEXT NOT NULL,
            UNIQUE (item_id, name)
        );
        CREATE TABLE role_members (
            seq       INTEGER PRIMARY KEY AUTOINCREMENT,
            role_seq  INTEGER NOT NULL REFERENCES roles (seq) ON DELETE CASCADE,
            name      TEXT NOT NULL COLLATE NOCASE,
            member_id TEXT,
            type      TEXT NOT NULL,
            UNIQUE (role_seq, name)
        );
        CREATE TABLE imports (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL UNIQUE,
            workspace_id TEXT NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
            name         TEXT NOT NULL,
            report_id    TEXT,
            report_type  TEXT,
            model_id     TEXT,
            created_at   INTEGER NOT NULL,
            completes_at INTEGER NOT NULL,
            failure_code    TEXT,
            failure_message TEXT
        );
        """;

    private const string WorkspaceColumns = "seq, id, display_name, description, type, capacity_id";
    private const string CapacityColumns = "seq, id, display_name, sku, region, state";
    private const string WorkspaceRoleColumns = "seq, principal_id, principal_type, role, name, user_name, group_type";
    private const string ItemColumns = "seq, id, workspace_id, type, display_name, description, logical_id, semantic_model_id, folder_id, parent_id";
    private const string FolderColumns = "seq, id, workspace_id, parent_id, display_name";

    // Gen1 dataflows are not Fabric items, so only a caller that asks for the type sees them.
    private const string TypeFilter = $"(type = $type OR ($type IS NULL AND type <> '{Kinds.Gen1Dataflow}'))";

    // The folder that contains a row is parent_id for folders, and folder_id for items.
    private const string InScope = """
        CASE WHEN NOT $recursive THEN {0} IS $root
             WHEN $root IS NULL THEN 1
             ELSE {0} IN (
                WITH RECURSIVE inside (id) AS (
                    SELECT $root UNION ALL SELECT folders.id FROM folders JOIN inside ON folders.parent_id = inside.id)
                SELECT id FROM inside)
        END
        """;

    private const string JobColumns = "seq, id, item_id, type, root_activity_id, outcome, started_at, ends_at, failure_code, failure_message, scheduled, compute, request";
    private const string ScheduleColumns = "seq, id, item_id, type, enabled, configuration, execution_data, created_at, checked_until";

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
                    Execute(FileSchema);
                    Execute(GitSchema);
                    Execute(DeploymentSchema);
                    Execute($"PRAGMA user_version = {SchemaVersion}");
                    AddCapacity(Capacity.Default);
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
    public void InTransaction(Action action) => InTransactionIf(() =>
    {
        action();
        return true;
    });

    /// <summary>
    /// Runs several store calls atomically, and keeps their changes only if the action returns true.
    /// Must not be nested in another transaction when it can return false.
    /// </summary>
    public void InTransactionIf(Func<bool> action)
    {
        lock (_gate)
        {
            if (_transaction is not null)
            {
                if (!action())
                {
                    throw new InvalidOperationException("A nested transaction cannot be rolled back on its own.");
                }

                return;
            }

            using var transaction = _connection.BeginTransaction();
            _transaction = transaction;
            try
            {
                if (action())
                {
                    transaction.Commit();
                }
            }
            finally
            {
                _transaction = null;
            }
        }
    }

    public void Clear() => InTransaction(() =>
    {
        Execute("DELETE FROM pipelines; DELETE FROM workspaces; DELETE FROM operations; DELETE FROM capacities");
        Execute(ClearGit);
        AddCapacity(Capacity.Default);
    });

    public Page<Capacity> ListCapacities(long after, int limit) => ReadPage(
        $"SELECT {CapacityColumns} FROM capacities WHERE seq > $after ORDER BY seq LIMIT $limit",
        limit, ReadCapacity, ("$after", after), ("$limit", limit + 1L));

    public Capacity GetCapacity(string id)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {CapacityColumns} FROM capacities WHERE id = $id", ReadCapacity, ("$id", id))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound(
                    "CapacityNotFound", $"Capacity {id} was not found. A seed can add it; see 'capacities' in textile's README.");
        }
    }

    public void AddCapacity(Capacity capacity) => Write(
        "INSERT INTO capacities (id, display_name, sku, region, state) VALUES ($id, $name, $sku, $region, $state)",
        null,
        ("$id", capacity.Id), ("$name", capacity.DisplayName), ("$sku", capacity.Sku), ("$region", capacity.Region),
        ("$state", capacity.State));

    /// <summary>Lists workspaces, or only those where textile's user has one of the roles.</summary>
    public Page<Workspace> ListWorkspaces(long after, int limit, IReadOnlyList<string>? roles = null) => ReadPage(
        $"""
        SELECT {WorkspaceColumns} FROM workspaces WHERE seq > $after AND ($roles IS NULL OR EXISTS (
            SELECT 1 FROM workspace_roles
            WHERE workspace_id = workspaces.id AND principal_id = $caller AND instr($roles, ',' || role || ',') > 0))
        ORDER BY seq LIMIT $limit
        """,
        limit, ReadWorkspace, ("$after", after), ("$limit", limit + 1L), ("$caller", WorkspaceRole.Caller.PrincipalId),
        ("$roles", roles is null ? null : $",{string.Join(',', roles)},"));

    public Workspace GetWorkspace(string id)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {WorkspaceColumns} FROM workspaces WHERE id = $id", ReadWorkspace, ("$id", id))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("WorkspaceNotFound", $"Workspace {id} was not found.");
        }
    }

    /// <summary>Adds a workspace, with textile's user as its Admin.</summary>
    public void AddWorkspace(Workspace workspace) => InTransaction(() =>
    {
        if (workspace.CapacityId is not null)
        {
            GetCapacity(workspace.CapacityId);
        }

        Write(
            "INSERT INTO workspaces (id, display_name, description, type, capacity_id) VALUES ($id, $name, $description, $type, $capacity)",
            WorkspaceNameTaken(workspace.DisplayName),
            ("$id", workspace.Id), ("$name", workspace.DisplayName), ("$description", workspace.Description),
            ("$type", workspace.Type), ("$capacity", workspace.CapacityId));
        AddWorkspaceRole(workspace.Id, WorkspaceRole.Caller);
    });

    public void SetCapacity(string workspaceId, string? capacityId)
    {
        lock (_gate)
        {
            Execute("UPDATE workspaces SET capacity_id = $capacity WHERE id = $id", ("$id", workspaceId), ("$capacity", capacityId));
        }
    }

    public Page<WorkspaceRole> ListWorkspaceRoles(string workspaceId, long after, int limit)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadPage(
                $"SELECT {WorkspaceRoleColumns} FROM workspace_roles WHERE workspace_id = $workspace AND seq > $after ORDER BY seq LIMIT $limit",
                limit, ReadWorkspaceRole, ("$workspace", workspaceId), ("$after", after), ("$limit", limit + 1L));
        }
    }

    public WorkspaceRole GetWorkspaceRole(string workspaceId, string principalId)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadAll(
                    $"SELECT {WorkspaceRoleColumns} FROM workspace_roles WHERE workspace_id = $workspace AND principal_id = $principal",
                    ReadWorkspaceRole, ("$workspace", workspaceId), ("$principal", principalId))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("RoleAssignmentNotFound", $"Role assignment {principalId} was not found.");
        }
    }

    public void AddWorkspaceRole(string workspaceId, WorkspaceRole role)
    {
        lock (_gate)
        {
            if (Scalar(
                """
                INSERT INTO workspace_roles (workspace_id, principal_id, principal_type, role, name, user_name, group_type)
                VALUES ($workspace, $principal, $type, $role, $name, $user, $group) ON CONFLICT DO NOTHING RETURNING seq
                """,
                ("$workspace", workspaceId), ("$principal", role.PrincipalId), ("$type", role.PrincipalType), ("$role", role.Role),
                ("$name", role.Name), ("$user", role.UserName), ("$group", role.GroupType)) is null)
            {
                throw ApiException.Conflict(
                    "PrincipalAlreadyHasWorkspaceRolePermissions", $"Principal {role.PrincipalId} already has a role in the workspace.");
            }
        }
    }

    public void UpdateWorkspaceRole(string workspaceId, WorkspaceRole role)
    {
        lock (_gate)
        {
            Execute("UPDATE workspace_roles SET role = $role WHERE workspace_id = $workspace AND principal_id = $principal",
                ("$workspace", workspaceId), ("$principal", role.PrincipalId), ("$role", role.Role));
        }
    }

    public void DeleteWorkspaceRole(string workspaceId, string principalId)
    {
        lock (_gate)
        {
            Execute("DELETE FROM workspace_roles WHERE workspace_id = $workspace AND principal_id = $principal",
                ("$workspace", workspaceId), ("$principal", principalId));
        }
    }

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
            if (FindStage(id) is not null)
            {
                throw ApiException.BadRequest(
                    "WorkspaceAssignedToDeploymentPipeline", "The workspace is assigned to a stage of a deployment pipeline. Unassign it first.");
            }

            Execute("DELETE FROM workspaces WHERE id = $id", ("$id", id));
        }
    }

    public Page<Folder> ListFolders(string workspaceId, FolderScope scope, long after, int limit)
    {
        lock (_gate)
        {
            CheckScope(workspaceId, scope);
            return ReadPage(
                $"""
                SELECT {FolderColumns} FROM folders
                WHERE workspace_id = $workspace AND {InScope.Replace("{0}", "parent_id", StringComparison.Ordinal)} AND seq > $after
                ORDER BY seq LIMIT $limit
                """,
                limit, ReadFolder, ("$workspace", workspaceId), ("$root", scope.Root), ("$recursive", scope.Recursive),
                ("$after", after), ("$limit", limit + 1L));
        }
    }

    public Folder GetFolder(string workspaceId, string id)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadAll(
                    $"SELECT {FolderColumns} FROM folders WHERE workspace_id = $workspace AND id = $id",
                    ReadFolder, ("$workspace", workspaceId), ("$id", id))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("FolderNotFound", "Could not find the requested folder.");
        }
    }

    public void AddFolder(Folder folder) => Write(
        "INSERT INTO folders (id, workspace_id, parent_id, display_name) VALUES ($id, $workspace, $parent, $name)",
        FolderNameTaken(folder.DisplayName),
        ("$id", folder.Id), ("$workspace", folder.WorkspaceId), ("$parent", folder.ParentId), ("$name", folder.DisplayName));

    public void UpdateFolder(Folder folder) => Write(
        "UPDATE folders SET parent_id = $parent, display_name = $name WHERE id = $id",
        FolderNameTaken(folder.DisplayName),
        ("$id", folder.Id), ("$parent", folder.ParentId), ("$name", folder.DisplayName));

    /// <summary>Deletes an empty folder.</summary>
    public void DeleteFolder(string id)
    {
        lock (_gate)
        {
            Execute("DELETE FROM folders WHERE id = $id", ("$id", id));
        }
    }

    /// <summary>Moves an item and everything that belongs to it, and returns them all.</summary>
    public IReadOnlyList<Item> MoveItem(string workspaceId, string id, string? folderId)
    {
        lock (_gate)
        {
            var item = GetItem(workspaceId, id);
            Execute("UPDATE items SET folder_id = $folder WHERE id = $id OR parent_id = $id", ("$id", id), ("$folder", folderId));
            return [item with { FolderId = folderId }, .. ListChildren(id)];
        }
    }

    public IReadOnlyList<Item> ListChildren(string itemId)
    {
        lock (_gate)
        {
            return [.. ReadAll($"SELECT {ItemColumns} FROM items WHERE parent_id = $id ORDER BY seq", ReadItem, ("$id", itemId))
                .Select(row => row.Value)];
        }
    }

    public Page<Item> ListItems(string workspaceId, string? type, long after, int limit, FolderScope? scope = null)
    {
        lock (_gate)
        {
            scope ??= FolderScope.Everything;
            CheckScope(workspaceId, scope);
            return ReadPage(
                $"""
                SELECT {ItemColumns} FROM items
                WHERE workspace_id = $workspace AND {TypeFilter}
                    AND {InScope.Replace("{0}", "folder_id", StringComparison.Ordinal)} AND seq > $after
                ORDER BY seq LIMIT $limit
                """,
                limit, ReadItem, ("$workspace", workspaceId), ("$type", type), ("$root", scope.Root),
                ("$recursive", scope.Recursive), ("$after", after), ("$limit", limit + 1L));
        }
    }

    /// <summary>Finds an item; a type mismatch counts as not found, as typed URLs require.</summary>
    public Item GetItem(string workspaceId, string id, string? type = null)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadAll(
                    $"SELECT {ItemColumns} FROM items WHERE workspace_id = $workspace AND id = $id AND {TypeFilter}",
                    ReadItem, ("$workspace", workspaceId), ("$id", id), ("$type", type))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("ItemNotFound", $"The requested item {id} was not found.");
        }
    }

    public Item? FindItem(string workspaceId, string type, string displayName)
    {
        lock (_gate)
        {
            return ReadAll(
                $"SELECT {ItemColumns} FROM items WHERE workspace_id = $workspace AND type = $type AND display_name = $name",
                ReadItem, ("$workspace", workspaceId), ("$type", type), ("$name", displayName))
                .Select(row => row.Value).SingleOrDefault();
        }
    }

    public Item? FindItem(string id)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {ItemColumns} FROM items WHERE id = $id", ReadItem, ("$id", id))
                .Select(row => row.Value).SingleOrDefault();
        }
    }

    /// <summary>Adds an item, and the SQL endpoint that every lakehouse has.</summary>
    public void AddItem(Item item) => InTransaction(() =>
    {
        CheckScope(item.WorkspaceId, new FolderScope(item.FolderId, false));
        Write(
            "INSERT INTO items (id, workspace_id, type, display_name, description, logical_id, folder_id, parent_id) VALUES ($id, $workspace, $type, $name, $description, $logical, $folder, $parent)",
            ItemNameTaken(item.DisplayName),
            ("$id", item.Id), ("$workspace", item.WorkspaceId), ("$type", item.Type), ("$name", item.DisplayName),
            ("$description", item.Description), ("$logical", item.LogicalId), ("$folder", item.FolderId),
            ("$parent", item.ParentId));
        if (item.Type == "Lakehouse")
        {
            AddItem(new Item(Guid.NewGuid().ToString(), item.WorkspaceId, "SQLEndpoint", item.DisplayName, "", null, FolderId: item.FolderId)
            {
                ParentId = item.Id,
            });
        }
    });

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
            InTransaction(() =>
            {
                // Items that belong to this one share its name.
                Write("UPDATE items SET display_name = $name WHERE parent_id = $id",
                    ItemNameTaken(updated.DisplayName), ("$id", id), ("$name", updated.DisplayName));
                Write("UPDATE items SET display_name = $name, description = $description WHERE id = $id",
                    ItemNameTaken(updated.DisplayName),
                    ("$id", id), ("$name", updated.DisplayName), ("$description", updated.Description));
            });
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

    /// <summary>Returns the stored definition, or null for an item created without one.</summary>
    public Definition? GetDefinition(string itemId)
    {
        lock (_gate)
        {
            var parts = ReadAll("SELECT seq, path, content FROM definition_parts WHERE item_id = $id ORDER BY seq",
                row => new DefinitionPart(row.GetString(1), row.GetFieldValue<byte[]>(2)), ("$id", itemId));
            return parts.Count == 0
                ? null
                : new Definition(
                    GetDefinitionFormat(itemId),
                    [.. parts.Select(part => part.Value)]);
        }
    }

    public string? GetDefinitionFormat(string itemId)
    {
        lock (_gate)
        {
            return Scalar("SELECT definition_format FROM items WHERE id = $id", ("$id", itemId)) as string;
        }
    }

    /// <summary>Replaces an item's whole definition, with the model binding and roles that come with it.</summary>
    public void SetDefinition(
        string itemId, Definition definition, string? semanticModelId, IReadOnlyList<Role> roles) => InTransaction(() =>
    {
        if (semanticModelId is not null
            && Scalar("SELECT 1 FROM items WHERE id = $id AND type = 'SemanticModel'", ("$id", semanticModelId)) is null)
        {
            throw ApiException.NotFound("SemanticModelNotFound", $"Semantic model {semanticModelId} was not found.");
        }

        Execute("DELETE FROM definition_parts WHERE item_id = $id", ("$id", itemId));
        foreach (var part in definition.Parts)
        {
            Execute("INSERT INTO definition_parts (item_id, path, content) VALUES ($id, $path, $content)",
                ("$id", itemId), ("$path", part.Path), ("$content", part.Content));
        }

        Execute("UPDATE items SET definition_format = $format, semantic_model_id = $model WHERE id = $id",
            ("$id", itemId), ("$format", definition.Format), ("$model", semanticModelId));
        SetRoles(itemId, roles);
    });

    public IReadOnlyList<StoredRole> ListRoles(string itemId)
    {
        lock (_gate)
        {
            return [.. ReadAll("SELECT seq, name, description, permission FROM roles WHERE item_id = $id ORDER BY seq",
                row => new StoredRole(
                    row.GetInt64(0), row.GetString(1), row.GetString(2), Enum.Parse<ModelPermission>(row.GetString(3))),
                ("$id", itemId)).Select(row => row.Value)];
        }
    }

    public IReadOnlyList<StoredRoleMember> ListRoleMembers(string itemId)
    {
        lock (_gate)
        {
            return [.. ReadAll(
                "SELECT m.seq, m.role_seq, m.name, m.member_id, m.type FROM role_members m JOIN roles r ON r.seq = m.role_seq WHERE r.item_id = $id ORDER BY m.seq",
                row => new StoredRoleMember(row.GetInt64(0), row.GetInt64(1), new RoleMember(
                    row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3), Enum.Parse<MemberType>(row.GetString(4)))),
                ("$id", itemId)).Select(row => row.Value)];
        }
    }

    public void AddRoleMember(string itemId, long roleId, RoleMember member)
    {
        lock (_gate)
        {
            var role = ListRoles(itemId).FirstOrDefault(role => role.Id == roleId)
                ?? throw ApiException.NotFound("RoleNotFound", "The role was not found in this semantic model.");
            if (!TryAddRoleMember(roleId, member))
            {
                throw ApiException.Conflict("MemberAlreadyExists", $"'{member.Name}' is already a member of role '{role.Name}'.");
            }
        }
    }

    public void DeleteRoleMember(string itemId, long memberId)
    {
        lock (_gate)
        {
            if (!ListRoleMembers(itemId).Any(member => member.Id == memberId))
            {
                throw ApiException.NotFound("MemberNotFound", "The role member was not found in this semantic model.");
            }

            Execute("DELETE FROM role_members WHERE seq = $seq", ("$seq", memberId));
        }
    }

    public void AddOperation(Operation operation)
    {
        lock (_gate)
        {
            Execute(
                "INSERT INTO operations (id, kind, workspace_id, item_id, format, created_at, completes_at, failure_code, failure_message) VALUES ($id, $kind, $workspace, $item, $format, $created, $completes, $code, $message)",
                ("$id", operation.Id), ("$kind", operation.Kind.ToString()), ("$workspace", operation.WorkspaceId),
                ("$item", operation.ItemId), ("$format", operation.Format),
                ("$created", operation.CreatedAt.UtcTicks), ("$completes", operation.CompletesAt.UtcTicks),
                ("$code", operation.Failure?.Code), ("$message", operation.Failure?.Message));
        }
    }

    public Operation GetOperation(string id)
    {
        lock (_gate)
        {
            return ReadAll(
                    "SELECT seq, id, kind, workspace_id, item_id, format, created_at, completes_at, failure_code, failure_message FROM operations WHERE id = $id",
                    row => new Operation(
                        row.GetString(1), Enum.Parse<OperationKind>(row.GetString(2)), row.GetString(3), row.GetString(4),
                        row.IsDBNull(5) ? null : row.GetString(5),
                        ReadTime(row, 6), ReadTime(row, 7), ReadFailure(row, 8)),
                    ("$id", id))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("OperationNotFound", $"Operation {id} was not found.");
        }
    }

    /// <summary>
    /// Records a job and its planned activities. With <paramref name="skipIfRunning"/>, it is recorded
    /// as skipped when the item already has an unfinished job of the same type.
    /// </summary>
    public void AddJob(Job job, IReadOnlyList<ActivityRun> activities, bool skipIfRunning) => InTransaction(() =>
    {
        if (skipIfRunning && IsJobRunning(job.ItemId, job.JobType, job.StartedAt))
        {
            job = job with { Outcome = JobOutcome.Deduped, EndsAt = job.StartedAt, Failure = null };
            activities = [];
        }

        Execute(
            "INSERT INTO jobs (id, item_id, type, root_activity_id, outcome, started_at, ends_at, failure_code, failure_message, scheduled, compute, request) VALUES ($id, $item, $type, $root, $outcome, $started, $ends, $code, $message, $scheduled, $compute, $request)",
            ("$id", job.Id), ("$item", job.ItemId), ("$type", job.JobType), ("$root", job.RootActivityId),
            ("$outcome", job.Outcome.ToString()), ("$started", job.StartedAt.UtcTicks), ("$ends", job.EndsAt.UtcTicks),
            ("$code", job.Failure?.Code), ("$message", job.Failure?.Message),
            ("$scheduled", job.Scheduled ? 1L : 0L), ("$compute", job.Compute), ("$request", job.Request));
        foreach (var activity in activities)
        {
            Execute(
                "INSERT INTO activity_runs (id, job_id, name, type, starts_at, ends_at) VALUES ($id, $job, $name, $type, $starts, $ends)",
                ("$id", activity.Id), ("$job", job.Id), ("$name", activity.Name), ("$type", activity.Type),
                ("$starts", activity.StartsAt.UtcTicks), ("$ends", activity.EndsAt.UtcTicks));
        }
    });

    public bool IsJobRunning(string itemId, string jobType, DateTimeOffset now)
    {
        lock (_gate)
        {
            return Scalar("SELECT 1 FROM jobs WHERE item_id = $item AND type = $type AND ends_at > $now LIMIT 1",
                ("$item", itemId), ("$type", jobType), ("$now", now.UtcTicks)) is not null;
        }
    }

    public void AddSchedule(Schedule schedule)
    {
        lock (_gate)
        {
            Execute(
                "INSERT INTO schedules (id, item_id, type, enabled, configuration, execution_data, created_at, checked_until) VALUES ($id, $item, $type, $enabled, $configuration, $data, $created, $checked)",
                ("$id", schedule.Id), ("$item", schedule.ItemId), ("$type", schedule.JobType),
                ("$enabled", schedule.Enabled ? 1L : 0L), ("$configuration", schedule.Configuration),
                ("$data", schedule.ExecutionData), ("$created", schedule.CreatedAt.UtcTicks),
                ("$checked", schedule.CheckedUntil.UtcTicks));
        }
    }

    public void UpdateSchedule(Schedule schedule)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE schedules SET enabled = $enabled, configuration = $configuration, execution_data = $data, checked_until = $checked WHERE id = $id",
                ("$id", schedule.Id), ("$enabled", schedule.Enabled ? 1L : 0L), ("$configuration", schedule.Configuration),
                ("$data", schedule.ExecutionData), ("$checked", schedule.CheckedUntil.UtcTicks));
        }
    }

    public void DeleteSchedule(string id)
    {
        lock (_gate)
        {
            Execute("DELETE FROM schedules WHERE id = $id", ("$id", id));
        }
    }

    /// <summary>All schedules of an item, whatever their job type.</summary>
    public IReadOnlyList<Schedule> ListSchedules(string itemId)
    {
        lock (_gate)
        {
            return [.. ReadAll($"SELECT {ScheduleColumns} FROM schedules WHERE item_id = $item ORDER BY seq",
                ReadSchedule, ("$item", itemId)).Select(row => row.Value)];
        }
    }

    public Page<Schedule> ListSchedules(string itemId, string jobType, long after, int limit) => ReadPage(
        $"SELECT {ScheduleColumns} FROM schedules WHERE item_id = $item AND type = $type AND seq > $after ORDER BY seq LIMIT $limit",
        limit, ReadSchedule, ("$item", itemId), ("$type", jobType), ("$after", after), ("$limit", limit + 1L));

    public Schedule GetSchedule(string itemId, string jobType, string id) =>
        ListSchedules(itemId).SingleOrDefault(schedule => schedule.Id == id && schedule.JobType == jobType)
            ?? throw ApiException.NotFound("ScheduleNotFound", $"Schedule {id} was not found.");

    public IReadOnlyList<Job> ListLatestJobs(string itemId, int limit)
    {
        lock (_gate)
        {
            return [.. ReadAll($"SELECT {JobColumns} FROM jobs WHERE item_id = $item ORDER BY seq DESC LIMIT $limit",
                ReadJob, ("$item", itemId), ("$limit", limit)).Select(row => row.Value)];
        }
    }

    public Page<Job> ListJobs(string itemId, long after, int limit) => ReadPage(
        $"SELECT {JobColumns} FROM jobs WHERE item_id = $item AND seq > $after ORDER BY seq LIMIT $limit",
        limit, ReadJob, ("$item", itemId), ("$after", after), ("$limit", limit + 1L));

    public Job GetJob(string itemId, string id) => FindJob(itemId, id) ?? throw JobNotFound(id);

    public Job? FindJob(string itemId, string id)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {JobColumns} FROM jobs WHERE item_id = $item AND id = $id",
                ReadJob, ("$item", itemId), ("$id", id)).Select(row => row.Value).SingleOrDefault();
        }
    }

    /// <summary>Finds a pipeline run by workspace, for the URL that does not name the pipeline.</summary>
    public Job GetPipelineJob(string workspaceId, string id)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return SingleJob(id, ReadAll(
                $"SELECT {JobColumns} FROM jobs WHERE id = $id AND item_id IN (SELECT id FROM items WHERE workspace_id = $workspace AND type = 'DataPipeline')",
                ReadJob, ("$id", id), ("$workspace", workspaceId)));
        }
    }

    public Job CancelJob(string itemId, string id, DateTimeOffset now)
    {
        lock (_gate)
        {
            var job = GetJob(itemId, id);
            if (now >= job.EndsAt)
            {
                throw ApiException.Conflict("JobAlreadyCompleted", $"Job instance {id} has already finished.");
            }

            job = job with { Outcome = JobOutcome.Cancelled, EndsAt = now, Failure = null };
            Execute("UPDATE jobs SET outcome = $outcome, ends_at = $ends, failure_code = NULL, failure_message = NULL WHERE id = $id",
                ("$id", id), ("$outcome", job.Outcome.ToString()), ("$ends", now.UtcTicks));
            return job;
        }
    }

    public IReadOnlyList<ActivityRun> ListActivityRuns(string jobId)
    {
        lock (_gate)
        {
            return [.. ReadAll("SELECT seq, id, name, type, starts_at, ends_at FROM activity_runs WHERE job_id = $job ORDER BY seq",
                row => new ActivityRun(row.GetString(1), row.GetString(2), row.GetString(3), ReadTime(row, 4), ReadTime(row, 5)),
                ("$job", jobId)).Select(row => row.Value)];
        }
    }

    public void AddImport(Import import)
    {
        lock (_gate)
        {
            Execute(
                "INSERT INTO imports (id, workspace_id, name, report_id, report_type, model_id, created_at, completes_at, failure_code, failure_message) VALUES ($id, $workspace, $name, $report, $type, $model, $created, $completes, $code, $message)",
                ("$id", import.Id), ("$workspace", import.WorkspaceId), ("$name", import.Name),
                ("$report", import.ReportId), ("$type", import.ReportType), ("$model", import.SemanticModelId),
                ("$created", import.CreatedAt.UtcTicks), ("$completes", import.CompletesAt.UtcTicks),
                ("$code", import.Failure?.Code), ("$message", import.Failure?.Message));
        }
    }

    public Import? FindImport(string workspaceId, string id) =>
        ListImports(workspaceId).SingleOrDefault(import => import.Id == id);

    public IReadOnlyList<Import> ListImports(string workspaceId)
    {
        lock (_gate)
        {
            return [.. ReadAll(
                "SELECT seq, id, workspace_id, name, report_id, report_type, model_id, created_at, completes_at, failure_code, failure_message FROM imports WHERE workspace_id = $workspace ORDER BY seq",
                row => new Import(
                    row.GetString(1), row.GetString(2), row.GetString(3),
                    row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5),
                    row.IsDBNull(6) ? null : row.GetString(6), ReadTime(row, 7), ReadTime(row, 8), ReadFailure(row, 9)),
                ("$workspace", workspaceId)).Select(row => row.Value)];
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

    private static ApiException FolderNameTaken(string name) =>
        ApiException.Conflict("FolderDisplayNameAlreadyInUse", $"Folder display name '{name}' is already used.");

    private static ApiException ItemNameTaken(string name) =>
        ApiException.Conflict("ItemDisplayNameAlreadyInUse", $"Item display name '{name}' is already used.");

    private static Capacity ReadCapacity(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5));

    private static WorkspaceRole ReadWorkspaceRole(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4),
        row.IsDBNull(5) ? null : row.GetString(5), row.IsDBNull(6) ? null : row.GetString(6));

    private static Workspace ReadWorkspace(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5));

    private static Item ReadItem(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5),
        row.IsDBNull(6) ? null : row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7),
        row.IsDBNull(8) ? null : row.GetString(8))
    {
        ParentId = row.IsDBNull(9) ? null : row.GetString(9),
    };

    private static Folder ReadFolder(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3), row.GetString(4));

    /// <summary>Checks that the workspace exists, and has the folder if there is one.</summary>
    private void CheckScope(string workspaceId, FolderScope scope)
    {
        if (scope.Root is null)
        {
            GetWorkspace(workspaceId);
        }
        else
        {
            GetFolder(workspaceId, scope.Root);
        }
    }

    /// <summary>
    /// Makes the roles match a new definition. Roles that remain keep their members, and members
    /// written in the definition are added.
    /// </summary>
    private void SetRoles(string itemId, IReadOnlyList<Role> roles)
    {
        foreach (var gone in ListRoles(itemId).Where(old =>
            !roles.Any(role => role.Name.Equals(old.Name, StringComparison.OrdinalIgnoreCase))))
        {
            Execute("DELETE FROM roles WHERE seq = $seq", ("$seq", gone.Id));
        }

        foreach (var role in roles)
        {
            var seq = (long)Scalar(
                """
                INSERT INTO roles (item_id, name, description, permission) VALUES ($item, $name, $description, $permission)
                ON CONFLICT (item_id, name) DO UPDATE
                    SET name = excluded.name, description = excluded.description, permission = excluded.permission
                RETURNING seq
                """,
                ("$item", itemId), ("$name", role.Name), ("$description", role.Description),
                ("$permission", role.Permission.ToString()))!;
            foreach (var member in role.Members)
            {
                TryAddRoleMember(seq, member);
            }
        }
    }

    private bool TryAddRoleMember(long roleId, RoleMember member) => Scalar(
        "INSERT INTO role_members (role_seq, name, member_id, type) VALUES ($role, $name, $id, $type) ON CONFLICT DO NOTHING RETURNING seq",
        ("$role", roleId), ("$name", member.Name), ("$id", member.MemberId), ("$type", member.Type.ToString())) is not null;

    private static Job ReadJob(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), Enum.Parse<JobOutcome>(row.GetString(5)),
        ReadTime(row, 6), ReadTime(row, 7), ReadFailure(row, 8))
    {
        Scheduled = row.GetInt64(10) != 0,
        Compute = row.IsDBNull(11) ? null : row.GetString(11),
        Request = row.IsDBNull(12) ? null : row.GetString(12),
    };

    private static Schedule ReadSchedule(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt64(4) != 0, row.GetString(5),
        row.IsDBNull(6) ? null : row.GetString(6), ReadTime(row, 7), ReadTime(row, 8));

    private static Job SingleJob(string id, List<(long Seq, Job Value)> rows) =>
        rows.Select(row => row.Value).SingleOrDefault()
            ?? throw JobNotFound(id);

    private static ApiException JobNotFound(string id) =>
        ApiException.NotFound("JobInstanceNotFound", $"Job instance {id} was not found.");

    private static Failure? ReadFailure(SqliteDataReader row, int column) =>
        row.IsDBNull(column) ? null : new Failure(row.GetString(column), row.GetString(column + 1));

    private static DateTimeOffset ReadTime(SqliteDataReader row, int column) => new(row.GetInt64(column), TimeSpan.Zero);

    private void Write(string sql, ApiException? nameTaken, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        lock (_gate)
        {
            try
            {
                Execute(sql, parameters);
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode is UniqueViolation or PrimaryKeyViolation)
            {
                throw nameTaken is not null && error.Message.Contains("display_name", StringComparison.Ordinal)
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

    private object? Scalar(string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(sql, parameters);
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
