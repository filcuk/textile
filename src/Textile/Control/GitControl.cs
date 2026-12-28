using System.Text;
using System.Text.Json.Serialization;
using Textile.Core;
using Textile.Fabric;

namespace Textile.Control;

/// <param name="From">The branch or commit to start from; a new branch is empty without it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddBranchRequest(GitProviderDetails? GitProviderDetails, string? From);

public sealed record BranchResponse(GitProviderDetails GitProviderDetails, string Head);

public sealed record BranchList(IReadOnlyList<BranchResponse> Value);

/// <summary>A file in a commit. A deleted path can also be a folder.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RepositoryFile(string? Path, string? Content, string? ContentBase64, bool? Deleted);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CommitFilesRequest(GitProviderDetails? GitProviderDetails, string? Message, IReadOnlyList<RepositoryFile>? Files);

public sealed record CommitResponse(string Id, string? Parent, string Message, DateTimeOffset CreatedAt)
{
    public static CommitResponse From(GitCommit commit) => new(commit.Id, commit.Parent, commit.Message, commit.CreatedAt);
}

public sealed record CommitList(IReadOnlyList<CommitResponse> Value);

public sealed record FileList(string Commit, IReadOnlyList<RepositoryFile> Files);

/// <summary>Stands in for <c>git clone</c> and <c>git push</c> against the built-in repositories.</summary>
public static class GitControl
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void MapGitControl(this IEndpointRouteBuilder routes)
    {
        const string Branches = "/_textile/git/branches";
        const string Commits = "/_textile/git/commits";

        routes.MapGet(Branches, (Store store) => Results.Ok(new BranchList([.. store.ListGitBranches().Select(Describe)])));

        routes.MapPost(Branches, async (HttpRequest request, Store store, TextileClock clock) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.AddBranchRequest);
            var repository = Git.ReadRepository(body.GitProviderDetails);
            var name = Git.ReadBranchName(body.GitProviderDetails!);
            GitBranch? branch = null;
            store.InTransaction(() =>
            {
                if (store.FindGitBranch(repository, name) is not null)
                {
                    throw ApiException.Conflict("BranchAlreadyExists", $"The branch '{name}' already exists.");
                }

                branch = new GitBranch(repository, name, string.IsNullOrEmpty(body.From)
                    ? store.AddGitCommit(null, "Start of the branch", clock.GetUtcNow(), new Dictionary<string, GitFile>()).Id
                    : FindCommit(store, repository, body.From));
                store.AddGitBranch(branch);
            });
            return Results.Ok(Describe(branch!));
        });

        routes.MapGet(Commits, (HttpRequest request, Store store) =>
        {
            var branch = FindBranch(store, ReadQuery(request));
            return Results.Ok(new CommitList([.. store.ListGitCommits(branch.Head).Select(CommitResponse.From)]));
        });

        routes.MapPost(Commits, async (HttpRequest request, Store store, TextileClock clock) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.CommitFilesRequest);
            GitCommit? commit = null;
            store.InTransaction(() =>
            {
                var branch = FindBranch(store, body.GitProviderDetails);
                var files = store.ReadGitFiles(branch.Head);
                Apply(files, Root(body.GitProviderDetails!), body.Files is { Count: > 0 } changes
                    ? changes
                    : throw ApiException.BadRequest("InvalidRequest", "files is required."));
                commit = store.AddGitCommit(branch.Head, body.Message ?? "", clock.GetUtcNow(), files);
                store.SetGitHead(branch, commit.Id);
            });
            return Results.Ok(CommitResponse.From(commit!));
        });

        routes.MapGet("/_textile/git/files", (HttpRequest request, Store store) =>
        {
            var details = ReadQuery(request);
            var branch = FindBranch(store, details);
            var commit = request.Query["commit"].ToString() is { Length: > 0 } wanted
                ? FindCommit(store, branch.Repository, wanted)
                : branch.Head;
            var root = Root(details);
            return Results.Ok(new FileList(commit, [.. store.ReadGitFiles(commit)
                .Where(file => file.Key.StartsWith(root, StringComparison.Ordinal))
                .Select(file => Describe(file.Key[root.Length..], file.Value.Content))]));
        });
    }

    private static void Apply(SortedDictionary<string, GitFile> files, string root, IReadOnlyList<RepositoryFile> changes)
    {
        foreach (var change in changes)
        {
            var path = change?.Path ?? "";
            if (path.Split('/').Any(part => part is "" or "." or "..") || path.Contains('\\') || path.Any(char.IsControl))
            {
                throw ApiException.BadRequest("InvalidRequest", $"'{path}' is not a valid path. Use forward slashes, and none at the start or end.");
            }

            path = root + path;
            var inside = files.Keys.Where(other => other.StartsWith($"{path}/", StringComparison.Ordinal)).ToList();
            switch (change)
            {
                case { Deleted: true, Content: null, ContentBase64: null }:
                    if (!files.Remove(path) && inside.Count == 0)
                    {
                        throw ApiException.BadRequest("InvalidRequest", $"There is no '{path}' to delete.");
                    }

                    inside.ForEach(other => files.Remove(other));
                    break;
                case { Deleted: not true, Content: { } text, ContentBase64: null }:
                    files[path] = GitFile.Of(text);
                    break;
                case { Deleted: not true, Content: null, ContentBase64: { } encoded }:
                    files[path] = GitFile.Of(Decode(path, encoded));
                    break;
                default:
                    throw ApiException.BadRequest("InvalidRequest", $"Give '{path}' one of content, contentBase64 or deleted.");
            }
        }

        foreach (var path in files.Keys)
        {
            for (var end = path.IndexOf('/'); end >= 0; end = path.IndexOf('/', end + 1))
            {
                if (files.ContainsKey(path[..end]))
                {
                    throw ApiException.BadRequest("InvalidRequest", $"'{path[..end]}' cannot be both a file and a folder.");
                }
            }
        }
    }

    private static byte[] Decode(string path, string encoded)
    {
        try
        {
            return Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            throw ApiException.BadRequest("InvalidRequest", $"contentBase64 of '{path}' is not valid Base64.");
        }
    }

    private static RepositoryFile Describe(string path, byte[] content)
    {
        try
        {
            return new RepositoryFile(path, StrictUtf8.GetString(content), null, null);
        }
        catch (DecoderFallbackException)
        {
            return new RepositoryFile(path, null, Convert.ToBase64String(content), null);
        }
    }

    private static BranchResponse Describe(GitBranch branch) =>
        new(GitProviderDetails.From(branch.Repository, branch.Name, null), branch.Head);

    /// <summary>The names that addresses use are those of <see cref="GitProviderDetails"/>.</summary>
    private static GitProviderDetails ReadQuery(HttpRequest request)
    {
        string? Value(string name) => request.Query[name].ToString() is { Length: > 0 } value ? value : null;
        return new GitProviderDetails(
            Value("gitProviderType"), Value("organizationName"), Value("projectName"), Value("ownerName"), Value("customDomainName"),
            Value("repositoryName"), Value("branchName"), Value("directoryName"));
    }

    private static string Root(GitProviderDetails details) =>
        Git.ReadDirectory(details).Trim('/') is { Length: > 0 } directory ? $"{directory}/" : "";

    private static GitBranch FindBranch(Store store, GitProviderDetails? details)
    {
        var repository = Git.ReadRepository(details);
        var name = Git.ReadBranchName(details!);
        return store.FindGitBranch(repository, name)
            ?? throw ApiException.NotFound("BranchNotFound", $"The branch '{name}' was not found in this repository.");
    }

    /// <summary>Finds a commit of the repository by the name of a branch, or by its ID.</summary>
    private static string FindCommit(Store store, GitRepository repository, string name) =>
        store.FindGitBranch(repository, name)?.Head
        ?? store.ListGitBranches()
            .Where(branch => branch.Repository.Key.Equals(repository.Key, StringComparison.OrdinalIgnoreCase))
            .SelectMany(branch => store.ListGitCommits(branch.Head))
            .FirstOrDefault(commit => commit.Id == name)?.Id
        ?? throw ApiException.NotFound("CommitNotFound", $"There is no branch or commit '{name}' in this repository.");
}
