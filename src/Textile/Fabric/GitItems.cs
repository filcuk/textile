using System.Text;
using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>An item as files, from a workspace or from Git.</summary>
/// <param name="ItemId">Null for an item from Git.</param>
/// <param name="Directory">Name of the directory of the item, without the folders above it.</param>
/// <param name="Files">
/// By path in the directory of the item. The entry <see cref="GitItems.FolderEntry"/> holds the folder that the
/// directory is in, so that moving an item is a change like any other.
/// </param>
public sealed record GitItem(
    string? ItemId, string? LogicalId, string Type, string Name, string Directory, IReadOnlyDictionary<string, GitFile> Files);

/// <summary>Turns workspace items into the files that Git integration stores, and finds items in a repository.</summary>
public static class GitItems
{
    public const string FolderEntry = "";
    private const string OldMetadata = "item.metadata.json";
    private const string ReportConnection = "definition.pbir";
    private const string ForbiddenCharacters = "\"/:<>\\*?|";

    /// <summary>Types without Git integration in Fabric, which ignores such items.</summary>
    private static readonly string[] NeverInGit = ["Dashboard", "Datamart", "MirroredWarehouse", Lakehouses.EndpointType, "WarehouseSnapshot"];

    /// <summary>Reads the items of a workspace. They keep the directories they had, or have in Git.</summary>
    public static List<GitItem> FromWorkspace(Store store, string workspaceId, IReadOnlyList<GitBase> bases, IReadOnlyList<GitItem> remote)
    {
        var folders = store.ListFolders(workspaceId, FolderScope.Everything, 0, int.MaxValue - 1).Rows.ToDictionary(folder => folder.Id);
        string PathOf(string? folderId) => folderId is null
            ? ""
            : Join(PathOf(folders[folderId].ParentId), folders[folderId].DisplayName);

        var items = store.ListItems(workspaceId, null, 0, int.MaxValue - 1).Rows.Where(item => IsInGit(item.Type)).ToList();
        var places = items.ToDictionary(item => item.Id, item => (Folder: PathOf(item.FolderId), Directory: ChooseDirectory(item, bases, remote)));
        return [.. items.Select(item =>
        {
            var definition = Definitions.Read(store, item, null);
            var files = definition.Parts.Append(DefinitionRules.BuildPlatform(item)).ToDictionary(
                part => part.Path,
                part => GitFile.Of(item.SemanticModelId is not null && part.Path == ReportConnection && places.TryGetValue(item.SemanticModelId, out var model)
                    ? ConnectByPath(part.Content, RelativePath(places[item.Id].Folder, Join(model.Folder, model.Directory)))
                    : part.Content));
            files[FolderEntry] = GitFile.Of(places[item.Id].Folder);
            return new GitItem(item.Id, item.LogicalId, item.Type, item.DisplayName, places[item.Id].Directory, files);
        })];
    }

    /// <summary>Finds the items below a directory of a repository. Files outside of items are ignored.</summary>
    public static List<GitItem> FromFiles(IReadOnlyDictionary<string, GitFile> files, string directory)
    {
        var root = Join(string.Join('/', directory.Split('/', StringSplitOptions.RemoveEmptyEntries)), "");
        var inside = files.Where(file => file.Key.StartsWith(root, StringComparison.Ordinal))
            .Select(file => (Path: file.Key[root.Length..], file.Value)).ToList();
        if (inside.Exists(file => file.Path is DefinitionRules.PlatformPath or OldMetadata))
        {
            throw DefinitionRules.Corrupted($"the connected directory '{directory}' is an item itself");
        }

        var items = new List<GitItem>();
        string? current = null;
        foreach (var place in inside.Select(file => Split(file.Path)).Where(path => path.Name is DefinitionRules.PlatformPath or OldMetadata)
            .Select(path => path.Folder).Where(folder => folder.Length > 0).Distinct().OrderBy(folder => folder + "/", StringComparer.Ordinal))
        {
            // An item directory can have such files of its own further down.
            if (current is not null && place.StartsWith(current, StringComparison.Ordinal))
            {
                continue;
            }

            current = place + "/";
            var own = inside.Where(file => file.Path.StartsWith(current, StringComparison.Ordinal))
                .ToDictionary(file => file.Path[current.Length..], file => file.Value);
            if (!own.TryGetValue(DefinitionRules.PlatformPath, out var platform))
            {
                throw ApiException.NotEmulated($"item directories with {OldMetadata}, such as '{root}{place}'");
            }

            var (type, name, logicalId) = ReadPlatform($"{root}{current}{DefinitionRules.PlatformPath}", platform.Content);
            if (Kinds.CanonicalType(type) is not { } known || !IsInGit(known))
            {
                continue;
            }

            if (items.Exists(item => item.LogicalId == logicalId))
            {
                throw DefinitionRules.Corrupted($"the logicalId in '{root}{current}{DefinitionRules.PlatformPath}' belongs to another item too");
            }

            var (folder, leaf) = Split(place);
            own[FolderEntry] = GitFile.Of(folder);
            items.Add(new GitItem(null, logicalId, known, name, leaf, own));
        }

        return items;
    }

    /// <summary>The name that a new directory of an item gets.</summary>
    public static string DirectoryName(string name, string type)
    {
        var text = new StringBuilder();
        foreach (var (index, character) in name.Index())
        {
            var isFirst = index == 0;
            var isLast = index == name.Length - 1;
            if (char.IsControl(character) || ForbiddenCharacters.Contains(character)
                || (character == ' ' && (isFirst || isLast)) || (character == '.' && isLast))
            {
                text.Append(System.Globalization.CultureInfo.InvariantCulture, $"&#{(int)character};");
            }
            else
            {
                text.Append(character);
            }
        }

        return $"{text}.{type}";
    }

    /// <summary>
    /// Whether two files mean the same. Line breaks, the layout of JSON, and a logical ID that the workspace
    /// does not know yet make no difference.
    /// </summary>
    public static bool AreEquivalent(string path, GitFile? a, GitFile? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (a.Hash == b.Hash)
        {
            return true;
        }

        if (!DefinitionRules.IsJson(path))
        {
            return path != FolderEntry && WithoutCarriageReturns(a.Content) == WithoutCarriageReturns(b.Content);
        }

        try
        {
            using var first = DefinitionRules.ParseJson(path, a.Content);
            using var second = DefinitionRules.ParseJson(path, b.Content);
            return path == DefinitionRules.PlatformPath
                ? PlatformKey(first.RootElement) is var x && PlatformKey(second.RootElement) is var y
                    && x with { LogicalId = null } == y with { LogicalId = null }
                    && (x.LogicalId is null || y.LogicalId is null || x.LogicalId == y.LogicalId)
                : JsonElement.DeepEquals(first.RootElement, second.RootElement);
        }
        catch (ApiException)
        {
            return false;
        }
    }

    public static string Join(string folder, string name) => folder.Length == 0 ? name : $"{folder}/{name}";

    private static bool IsInGit(string type) =>
        Kinds.Find(type) is not null
        || (NeverInGit.Contains(type) ? false : throw ApiException.NotEmulated($"Git integration of items of type {type}"));

    /// <summary>The directory follows the name of the item, unless somebody gave it another name in Git.</summary>
    private static string ChooseDirectory(Item item, IReadOnlyList<GitBase> bases, IReadOnlyList<GitItem> remote)
    {
        var synced = bases.FirstOrDefault(entry => entry.ItemId == item.Id);
        var known = synced is not null
            ? (synced.Directory, synced.Name)
            : item.LogicalId is not null && remote.FirstOrDefault(other => other.LogicalId == item.LogicalId) is { } found
                ? (found.Directory, found.Name)
                : (Directory: "", Name: "");
        return known.Directory.Length > 0 && known.Directory != DirectoryName(known.Name, item.Type)
            ? known.Directory
            : DirectoryName(item.DisplayName, item.Type);
    }

    /// <summary>The path from an item directory in a folder to another item directory.</summary>
    private static string RelativePath(string fromFolder, string to)
    {
        var from = fromFolder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var target = to.Split('/');
        var shared = from.Zip(target.SkipLast(1)).TakeWhile(pair => pair.First == pair.Second).Count();
        return string.Join('/', [.. Enumerable.Repeat("..", from.Length - shared + 1), .. target.Skip(shared)]);
    }

    /// <summary>Git stores the model of a report as a path if it is in the same workspace.</summary>
    private static byte[] ConnectByPath(byte[] content, string path)
    {
        using var document = DefinitionRules.ParseJson(ReportConnection, content);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            json.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name != "datasetReference")
                {
                    property.WriteTo(json);
                    continue;
                }

                json.WriteStartObject(property.Name);
                json.WriteStartObject("byPath");
                json.WriteString("path", path);
                json.WriteEndObject();
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static (string Type, string Name, string LogicalId) ReadPlatform(string path, byte[] content)
    {
        using var document = DefinitionRules.ParseJson(path, content);
        var platform = PlatformKey(document.RootElement);
        return (
            platform.Type ?? throw DefinitionRules.Corrupted($"'{path}' has no metadata.type"),
            string.IsNullOrWhiteSpace(platform.Name) ? throw DefinitionRules.Corrupted($"'{path}' has no metadata.displayName") : platform.Name,
            platform.LogicalId ?? throw DefinitionRules.Corrupted($"'{path}' has no valid config.logicalId"));
    }

    private static PlatformContent PlatformKey(JsonElement root)
    {
        var metadata = DefinitionRules.Property(root, "metadata");
        var logicalId = DefinitionRules.Text(DefinitionRules.Property(root, "config"), "logicalId");
        return new PlatformContent(
            DefinitionRules.Text(metadata, "type"),
            DefinitionRules.Text(metadata, "displayName"),
            DefinitionRules.Text(metadata, "description") ?? "",
            Guid.TryParse(logicalId, out var id) && id != Guid.Empty ? id.ToString() : null);
    }

    private static (string Folder, string Name) Split(string path) =>
        path.LastIndexOf('/') is var end and >= 0 ? (path[..end], path[(end + 1)..]) : ("", path);

    private static string WithoutCarriageReturns(byte[] content) =>
        Encoding.Latin1.GetString(content).Replace("\r\n", "\n", StringComparison.Ordinal);

    private sealed record PlatformContent(string? Type, string? Name, string Description, string? LogicalId);
}
