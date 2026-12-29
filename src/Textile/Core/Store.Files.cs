using Microsoft.Data.Sqlite;

namespace Textile.Core;

/// <summary>Files and folders of OneLake. Only what was created is stored, not the folders that every item has.</summary>
public sealed partial class Store
{
    private const string FileSchema = """
        CREATE TABLE files (
            seq           INTEGER PRIMARY KEY AUTOINCREMENT,
            item_id       TEXT NOT NULL REFERENCES items (id) ON DELETE CASCADE,
            path          TEXT NOT NULL,
            is_directory  INTEGER NOT NULL,
            length        INTEGER NOT NULL,
            etag          TEXT NOT NULL,
            created_at    INTEGER NOT NULL,
            modified_at   INTEGER NOT NULL,
            content_type  TEXT,
            encoding      TEXT,
            language      TEXT,
            disposition   TEXT,
            cache_control TEXT,
            md5           TEXT,
            properties    TEXT,
            UNIQUE (item_id, path)
        );
        -- Content, in the pieces it arrived in. Those from the length of the file on are not flushed yet.
        CREATE TABLE file_blocks (
            file_seq INTEGER NOT NULL REFERENCES files (seq) ON DELETE CASCADE,
            position INTEGER NOT NULL,
            data     BLOB NOT NULL,
            PRIMARY KEY (file_seq, position)
        );
        """;

    private const string FileColumns = "seq, item_id, path, is_directory, length, etag, created_at, modified_at, content_type, encoding, language, disposition, cache_control, md5, properties";

    // Everything below a folder. "0" is the character after "/", so this can use the index.
    private const string Below = "item_id = $item AND path > $path || '/' AND path < $path || '0'";

    public Workspace? FindWorkspace(string displayName)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {WorkspaceColumns} FROM workspaces WHERE display_name = $name", ReadWorkspace, ("$name", displayName))
                .Select(row => row.Value).FirstOrDefault();
        }
    }

    public StoredFile? FindFile(string itemId, string path)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {FileColumns} FROM files WHERE item_id = $item AND path = $path", ReadFile, ("$item", itemId), ("$path", path))
                .Select(row => row.Value).FirstOrDefault();
        }
    }

    public IReadOnlyList<StoredFile> ListFiles(string itemId, string folder, bool recursive)
    {
        lock (_gate)
        {
            return [.. ReadAll(
                $"SELECT {FileColumns} FROM files WHERE {Below} AND ($recursive OR instr(substr(path, length($path) + 2), '/') = 0)",
                ReadFile, ("$item", itemId), ("$path", folder), ("$recursive", recursive)).Select(row => row.Value)];
        }
    }

    /// <summary>The folders of Delta tables, which are directly in <c>Tables</c> and hold a transaction log.</summary>
    public Page<StoredFile> ListTables(string itemId, long after, int limit) => ReadPage(
        $"""
        SELECT {FileColumns} FROM files
        WHERE {Below} AND is_directory AND instr(substr(path, length($path) + 2), '/') = 0 AND seq > $after
            AND EXISTS (SELECT 1 FROM files AS log WHERE log.item_id = files.item_id AND log.path = files.path || '/_delta_log' AND log.is_directory)
        ORDER BY seq LIMIT $limit
        """,
        limit, ReadFile, ("$item", itemId), ("$path", "Tables"), ("$after", after), ("$limit", limit + 1));

    /// <summary>Adds an empty file or a folder.</summary>
    public void AddFile(StoredFile file)
    {
        lock (_gate)
        {
            Execute(
                """
                INSERT INTO files (item_id, path, is_directory, length, etag, created_at, modified_at,
                    content_type, encoding, language, disposition, cache_control, md5, properties)
                VALUES ($item, $path, $directory, 0, $etag, $created, $modified,
                    $type, $encoding, $language, $disposition, $cache, $md5, $properties)
                """,
                FileParameters(file));
        }
    }

    /// <summary>Changes everything but the content and place of a file.</summary>
    public void UpdateFile(StoredFile file)
    {
        lock (_gate)
        {
            Execute(
                """
                UPDATE files SET length = $length, etag = $etag, modified_at = $modified, content_type = $type, encoding = $encoding,
                    language = $language, disposition = $disposition, cache_control = $cache, md5 = $md5, properties = $properties
                WHERE item_id = $item AND path = $path
                """,
                FileParameters(file));
        }
    }

    /// <summary>Moves a file, or a folder with everything in it.</summary>
    public void MoveFile(StoredFile file, string itemId, string path)
    {
        lock (_gate)
        {
            Execute(
                $"UPDATE files SET item_id = $newItem, path = $newPath || substr(path, length($path) + 1) WHERE (item_id = $item AND path = $path) OR ({Below})",
                ("$item", file.ItemId), ("$path", file.Path), ("$newItem", itemId), ("$newPath", path));
        }
    }

    /// <summary>Deletes a file, or a folder with everything in it.</summary>
    public void DeleteFile(StoredFile file)
    {
        lock (_gate)
        {
            Execute($"DELETE FROM files WHERE (item_id = $item AND path = $path) OR ({Below})", ("$item", file.ItemId), ("$path", file.Path));
        }
    }

    /// <summary>Stores a piece of content that is not part of the file yet. A repeated one replaces the first.</summary>
    public void AddBlock(StoredFile file, long position, byte[] data)
    {
        lock (_gate)
        {
            Execute(
                "INSERT OR REPLACE INTO file_blocks (file_seq, position, data) SELECT seq, $position, $data FROM files WHERE item_id = $item AND path = $path",
                ("$item", file.ItemId), ("$path", file.Path), ("$position", position), ("$data", data));
        }
    }

    /// <summary>Position and length of the pieces that are not part of the file yet, in order.</summary>
    public IReadOnlyList<(long Position, long Length)> ListNewBlocks(StoredFile file)
    {
        lock (_gate)
        {
            return [.. ReadAll(
                """
                SELECT position, length(data) FROM file_blocks
                WHERE file_seq = (SELECT seq FROM files WHERE item_id = $item AND path = $path) AND position >= $length ORDER BY position
                """,
                row => row.GetInt64(1), ("$item", file.ItemId), ("$path", file.Path), ("$length", file.Length))];
        }
    }

    public void DeleteBlocks(StoredFile file, long from)
    {
        lock (_gate)
        {
            Execute(
                "DELETE FROM file_blocks WHERE file_seq = (SELECT seq FROM files WHERE item_id = $item AND path = $path) AND position >= $from",
                ("$item", file.ItemId), ("$path", file.Path), ("$from", from));
        }
    }

    /// <summary>Reads a file together with a part of its content. The part is chosen once the file is known.</summary>
    public (StoredFile File, IReadOnlyList<ReadOnlyMemory<byte>> Content)? ReadContent(
        string itemId, string path, Func<StoredFile, (long Start, long End)> choose)
    {
        lock (_gate)
        {
            if (FindFile(itemId, path) is not { } file)
            {
                return null;
            }

            var (start, end) = choose(file);
            return (file, [.. ReadAll(
                """
                SELECT position, data FROM file_blocks
                WHERE file_seq = (SELECT seq FROM files WHERE item_id = $item AND path = $path)
                    AND position < $end AND position + length(data) > $start ORDER BY position
                """,
                row => row.GetFieldValue<byte[]>(1), ("$item", itemId), ("$path", path), ("$start", start), ("$end", end))
                .Select(block => new ReadOnlyMemory<byte>(block.Value)[
                    (int)Math.Max(0, start - block.Seq)..(int)Math.Min(block.Value.Length, end - block.Seq)])]);
        }
    }

    private static (string, object?)[] FileParameters(StoredFile file) =>
    [
        ("$item", file.ItemId), ("$path", file.Path), ("$directory", file.IsDirectory), ("$length", file.Length), ("$etag", file.ETag),
        ("$created", file.CreatedAt.UtcTicks), ("$modified", file.ModifiedAt.UtcTicks), ("$type", file.Headers.Type),
        ("$encoding", file.Headers.Encoding), ("$language", file.Headers.Language), ("$disposition", file.Headers.Disposition),
        ("$cache", file.Headers.CacheControl), ("$md5", file.Headers.Md5), ("$properties", file.Properties),
    ];

    private static StoredFile ReadFile(SqliteDataReader row)
    {
        string? Text(int column) => row.IsDBNull(column) ? null : row.GetString(column);
        return new StoredFile(
            row.GetString(1), row.GetString(2), row.GetBoolean(3), row.GetInt64(4), row.GetString(5), ReadTime(row, 6), ReadTime(row, 7),
            new ContentHeaders(Text(8), Text(9), Text(10), Text(11), Text(12), Text(13)), Text(14));
    }
}
