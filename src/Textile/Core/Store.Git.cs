using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Textile.Core;

/// <summary>The built-in Git repositories, and the workspaces connected to them.</summary>
public sealed partial class Store
{
    private const string GitSchema = """
        CREATE TABLE git_branches (
            seq        INTEGER PRIMARY KEY AUTOINCREMENT,
            repository TEXT NOT NULL COLLATE NOCASE,
            name       TEXT NOT NULL,
            head       TEXT NOT NULL REFERENCES git_commits (id),
            UNIQUE (repository, name)
        );
        CREATE TABLE git_commits (
            seq        INTEGER PRIMARY KEY AUTOINCREMENT,
            id         TEXT NOT NULL UNIQUE,
            parent_id  TEXT REFERENCES git_commits (id),
            message    TEXT NOT NULL,
            created_at INTEGER NOT NULL
        );
        CREATE TABLE git_contents (
            hash TEXT PRIMARY KEY,
            data BLOB NOT NULL
        );
        -- Every file that a commit has, whether it changed or not.
        CREATE TABLE git_files (
            commit_id TEXT NOT NULL REFERENCES git_commits (id),
            path      TEXT NOT NULL,
            hash      TEXT NOT NULL REFERENCES git_contents (hash),
            PRIMARY KEY (commit_id, path)
        );
        CREATE TABLE git_connections (
            seq           INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id  TEXT NOT NULL UNIQUE REFERENCES workspaces (id) ON DELETE CASCADE,
            repository    TEXT NOT NULL,
            branch        TEXT NOT NULL,
            directory     TEXT NOT NULL,
            credentials   TEXT NOT NULL,
            connection_id TEXT,
            initialized   INTEGER NOT NULL,
            head          TEXT,
            synced_at     INTEGER
        );
        CREATE TABLE git_bases (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id TEXT NOT NULL REFERENCES git_connections (workspace_id) ON DELETE CASCADE,
            -- The item may be gone by now.
            item_id      TEXT,
            logical_id   TEXT,
            type         TEXT NOT NULL,
            display_name TEXT NOT NULL,
            directory    TEXT NOT NULL
        );
        CREATE INDEX git_bases_workspace ON git_bases (workspace_id);
        CREATE TABLE git_base_files (
            base_seq  INTEGER NOT NULL REFERENCES git_bases (seq) ON DELETE CASCADE,
            is_remote INTEGER NOT NULL,
            path      TEXT NOT NULL,
            hash      TEXT NOT NULL,
            PRIMARY KEY (base_seq, is_remote, path)
        );
        """;

    private const string ClearGit =
        "DELETE FROM git_branches; DELETE FROM git_files; DELETE FROM git_contents; UPDATE git_commits SET parent_id = NULL; DELETE FROM git_commits";

    public IReadOnlyList<GitBranch> ListGitBranches()
    {
        lock (_gate)
        {
            return [.. ReadAll("SELECT seq, repository, name, head FROM git_branches ORDER BY seq", ReadGitBranch).Select(row => row.Value)];
        }
    }

    public GitBranch? FindGitBranch(GitRepository repository, string name)
    {
        lock (_gate)
        {
            return ReadAll(
                "SELECT seq, repository, name, head FROM git_branches WHERE repository = $repository AND name = $name",
                ReadGitBranch, ("$repository", repository.Key), ("$name", name)).Select(row => row.Value).SingleOrDefault();
        }
    }

    /// <summary>Adds a branch that starts at an existing commit.</summary>
    public void AddGitBranch(GitBranch branch)
    {
        lock (_gate)
        {
            Execute("INSERT INTO git_branches (repository, name, head) VALUES ($repository, $name, $head)",
                ("$repository", branch.Repository.Key), ("$name", branch.Name), ("$head", branch.Head));
        }
    }

    public void SetGitHead(GitBranch branch, string head)
    {
        lock (_gate)
        {
            Execute("UPDATE git_branches SET head = $head WHERE repository = $repository AND name = $name",
                ("$repository", branch.Repository.Key), ("$name", branch.Name), ("$head", head));
        }
    }

    /// <summary>Stores a commit with all its files. No branch points to it yet.</summary>
    public GitCommit AddGitCommit(string? parent, string message, DateTimeOffset now, IReadOnlyDictionary<string, GitFile> files)
    {
        var commit = new GitCommit(RandomNumberGenerator.GetHexString(40, lowercase: true), parent, message, now);
        InTransaction(() =>
        {
            Execute("INSERT INTO git_commits (id, parent_id, message, created_at) VALUES ($id, $parent, $message, $created)",
                ("$id", commit.Id), ("$parent", parent), ("$message", message), ("$created", now.UtcTicks));
            foreach (var (path, file) in files)
            {
                Execute("INSERT OR IGNORE INTO git_contents (hash, data) VALUES ($hash, $data)", ("$hash", file.Hash), ("$data", file.Content));
                Execute("INSERT INTO git_files (commit_id, path, hash) VALUES ($commit, $path, $hash)",
                    ("$commit", commit.Id), ("$path", path), ("$hash", file.Hash));
            }
        });
        return commit;
    }

    /// <summary>A commit and everything before it, latest first.</summary>
    public IReadOnlyList<GitCommit> ListGitCommits(string head)
    {
        lock (_gate)
        {
            return [.. ReadAll(
                """
                WITH RECURSIVE history (id) AS (
                    SELECT $head UNION ALL SELECT parent_id FROM git_commits JOIN history USING (id) WHERE parent_id IS NOT NULL)
                SELECT seq, id, parent_id, message, created_at FROM git_commits WHERE id IN (SELECT id FROM history) ORDER BY seq DESC
                """,
                row => new GitCommit(row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2), row.GetString(3), ReadTime(row, 4)),
                ("$head", head)).Select(row => row.Value)];
        }
    }

    /// <summary>All files of a commit by path.</summary>
    public SortedDictionary<string, GitFile> ReadGitFiles(string commit)
    {
        lock (_gate)
        {
            return new SortedDictionary<string, GitFile>(ReadAll(
                "SELECT 0, path, hash, data FROM git_files JOIN git_contents USING (hash) WHERE commit_id = $commit",
                row => (Path: row.GetString(1), File: new GitFile(row.GetString(2), row.GetFieldValue<byte[]>(3))), ("$commit", commit))
                .ToDictionary(row => row.Value.Path, row => row.Value.File), StringComparer.Ordinal);
        }
    }

    public GitConnection? FindGitConnection(string workspaceId)
    {
        lock (_gate)
        {
            GetWorkspace(workspaceId);
            return ReadAll(
                """
                SELECT seq, workspace_id, repository, branch, directory, credentials, connection_id, initialized, head, synced_at
                FROM git_connections WHERE workspace_id = $workspace
                """,
                row => new GitConnection(
                    row.GetString(1), GitRepository.Parse(row.GetString(2)), row.GetString(3), row.GetString(4), row.GetString(5),
                    row.IsDBNull(6) ? null : row.GetString(6), row.GetBoolean(7), row.IsDBNull(8) ? null : row.GetString(8),
                    row.IsDBNull(9) ? null : ReadTime(row, 9)),
                ("$workspace", workspaceId)).Select(row => row.Value).SingleOrDefault();
        }
    }

    /// <summary>Adds the connection of a workspace, or changes everything but its place in Git.</summary>
    public void SetGitConnection(GitConnection connection)
    {
        lock (_gate)
        {
            Execute(
                """
                INSERT INTO git_connections (workspace_id, repository, branch, directory, credentials, connection_id, initialized, head, synced_at)
                VALUES ($workspace, $repository, $branch, $directory, $credentials, $connection, $initialized, $head, $synced)
                ON CONFLICT (workspace_id) DO UPDATE SET credentials = excluded.credentials, connection_id = excluded.connection_id,
                    initialized = excluded.initialized, head = excluded.head, synced_at = excluded.synced_at
                """,
                ("$workspace", connection.WorkspaceId), ("$repository", connection.Repository.Key), ("$branch", connection.Branch),
                ("$directory", connection.Directory), ("$credentials", connection.Credentials), ("$connection", connection.ConnectionId),
                ("$initialized", connection.Initialized), ("$head", connection.Head), ("$synced", connection.SyncedAt?.UtcTicks));
        }
    }

    public void DeleteGitConnection(string workspaceId)
    {
        lock (_gate)
        {
            Execute("DELETE FROM git_connections WHERE workspace_id = $workspace", ("$workspace", workspaceId));
        }
    }

    public IReadOnlyList<GitBase> ListGitBases(string workspaceId)
    {
        lock (_gate)
        {
            var files = ReadAll(
                """
                SELECT base_seq, is_remote, path, hash FROM git_base_files
                WHERE base_seq IN (SELECT seq FROM git_bases WHERE workspace_id = $workspace)
                """,
                row => (IsRemote: row.GetBoolean(1), Path: row.GetString(2), Hash: row.GetString(3)), ("$workspace", workspaceId))
                .ToLookup(row => (row.Seq, row.Value.IsRemote), row => row.Value);
            Dictionary<string, string> Side(long seq, bool remote) => files[(seq, remote)].ToDictionary(file => file.Path, file => file.Hash);

            return [.. ReadAll(
                "SELECT seq, item_id, logical_id, type, display_name, directory FROM git_bases WHERE workspace_id = $workspace ORDER BY seq",
                row => new GitBase(
                    row.IsDBNull(1) ? null : row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2), row.GetString(3), row.GetString(4),
                    row.GetString(5), Side(row.GetInt64(0), false), Side(row.GetInt64(0), true)),
                ("$workspace", workspaceId)).Select(row => row.Value)];
        }
    }

    public void SetGitBases(string workspaceId, IEnumerable<GitBase> bases) => InTransaction(() =>
    {
        Execute("DELETE FROM git_bases WHERE workspace_id = $workspace", ("$workspace", workspaceId));
        foreach (var entry in bases)
        {
            var seq = Scalar(
                """
                INSERT INTO git_bases (workspace_id, item_id, logical_id, type, display_name, directory)
                VALUES ($workspace, $item, $logical, $type, $name, $directory) RETURNING seq
                """,
                ("$workspace", workspaceId), ("$item", entry.ItemId), ("$logical", entry.LogicalId), ("$type", entry.Type),
                ("$name", entry.Name), ("$directory", entry.Directory));
            foreach (var (remote, files) in new[] { (false, entry.Workspace), (true, entry.Remote) })
            {
                foreach (var (path, hash) in files)
                {
                    Execute("INSERT INTO git_base_files (base_seq, is_remote, path, hash) VALUES ($base, $remote, $path, $hash)",
                        ("$base", seq), ("$remote", remote), ("$path", path), ("$hash", hash));
                }
            }
        }
    });

    /// <summary>Whether an operation that changes the workspace or its Git state has not finished.</summary>
    public bool IsGitBusy(string workspaceId, DateTimeOffset now)
    {
        lock (_gate)
        {
            return Scalar(
                "SELECT 1 FROM operations WHERE workspace_id = $workspace AND kind IN ($init, $commit, $update) AND completes_at > $now LIMIT 1",
                ("$workspace", workspaceId), ("$now", now.UtcTicks), ("$init", nameof(OperationKind.InitializeGitConnection)),
                ("$commit", nameof(OperationKind.CommitToGit)), ("$update", nameof(OperationKind.UpdateFromGit))) is not null;
        }
    }

    /// <summary>The reports of a semantic model, in every workspace.</summary>
    public IReadOnlyList<Item> ListBoundReports(string modelId)
    {
        lock (_gate)
        {
            return [.. ReadAll($"SELECT {ItemColumns} FROM items WHERE semantic_model_id = $id ORDER BY seq", ReadItem, ("$id", modelId))
                .Select(row => row.Value)];
        }
    }

    public void SetLogicalId(string itemId, string logicalId)
    {
        lock (_gate)
        {
            Execute("UPDATE items SET logical_id = $logical WHERE id = $id", ("$id", itemId), ("$logical", logicalId));
        }
    }

    private static GitBranch ReadGitBranch(SqliteDataReader row) =>
        new(GitRepository.Parse(row.GetString(1)), row.GetString(2), row.GetString(3));
}
