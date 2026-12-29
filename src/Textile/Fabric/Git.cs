using Textile.Core;

namespace Textile.Fabric;

/// <summary>Where a workspace is connected to. Which names are present depends on the provider.</summary>
public sealed record GitProviderDetails(
    string? GitProviderType, string? OrganizationName, string? ProjectName, string? OwnerName, string? CustomDomainName,
    string? RepositoryName, string? BranchName, string? DirectoryName)
{
    public static GitProviderDetails From(GitRepository repository, string branch, string? directory)
    {
        var isGitHub = repository.Provider == GitRepository.GitHub;
        return new GitProviderDetails(
            repository.Provider, isGitHub ? null : repository.Owner, repository.Project, isGitHub ? repository.Owner : null,
            repository.Domain, repository.Name, branch, directory);
    }
}

/// <summary>Credentials in requests and responses.</summary>
public sealed record GitCredentials(string? Source, string? ConnectionId);

public sealed record GitConnectRequest(
    GitProviderDetails? GitProviderDetails, GitCredentials? MyGitCredentials, System.Text.Json.JsonElement? ConnectionSettings);

public sealed record GitSyncDetails(string Head, string LastSyncTime);

public sealed record GitConnectionResponse(
    GitProviderDetails? GitProviderDetails, GitSyncDetails? GitSyncDetails, string GitConnectionState, string? GitConnectionType);

public sealed record InitializeGitConnectionRequest(string? InitializationStrategy);

public sealed record InitializeGitConnectionResponse(string RequiredAction, string? WorkspaceHead, string RemoteCommitHash);

public sealed record GitItemIdentifier(string? ObjectId, string? LogicalId);

public sealed record GitItemMetadata(GitItemIdentifier ItemIdentifier, string ItemType, string DisplayName);

public sealed record GitFileChange(string Path, string? WorkspaceChange, string? RemoteChange, string ConflictType);

public sealed record GitItemChange(
    GitItemMetadata ItemMetadata, string? WorkspaceChange, string? RemoteChange, string ConflictType,
    IReadOnlyList<GitFileChange>? FileChanges);

public sealed record GitStatusResponse(string WorkspaceHead, string RemoteCommitHash, IReadOnlyList<GitItemChange> Changes);

/// <summary>Git integration: connecting a workspace to a branch, and comparing the two.</summary>
public static class Git
{
    private const string Automatic = "Automatic";
    private const string Configured = "ConfiguredConnection";
    private const string None = "None";
    public const string PreferRemote = "PreferRemote";
    public const string PreferWorkspace = "PreferWorkspace";
    private const string WithFiles = "files";

    public static void MapGit(this IEndpointRouteBuilder routes)
    {
        const string Root = "/v1/workspaces/{workspaceId}/git";

        routes.MapGet($"{Root}/connection", (string workspaceId, Store store) =>
            Results.Ok(Describe(store.FindGitConnection(RequestReader.ParseId(workspaceId, "workspaceId")))));

        routes.MapPost($"{Root}/connect", async (string workspaceId, HttpRequest request, Store store) =>
        {
            var id = RequestReader.ParseId(workspaceId, "workspaceId");
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.GitConnectRequest);
            store.InTransaction(() => Connect(store, id, body));
            return Results.Ok();
        });

        routes.MapPost($"{Root}/disconnect", (string workspaceId, Store store) =>
        {
            store.DeleteGitConnection(Find(store, workspaceId).WorkspaceId);
            return Results.Ok();
        });

        routes.MapGet($"{Root}/myGitCredentials", (string workspaceId, Store store) =>
        {
            var connection = Find(store, workspaceId);
            return Results.Ok(new GitCredentials(connection.Credentials, connection.ConnectionId));
        });

        routes.MapPatch($"{Root}/myGitCredentials", async (string workspaceId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.GitCredentials);
            var connection = Find(store, workspaceId);
            var credentials = CheckCredentials(body, connection.Repository.Provider);
            store.SetGitConnection(connection with { Credentials = credentials.Source!, ConnectionId = credentials.ConnectionId });
            return Results.Ok(credentials);
        });

        routes.MapPost($"{Root}/initializeConnection", async (
            string workspaceId, HttpContext context, Store store, Operations operations, TextileClock clock) =>
        {
            var body = await context.Request.ReadOptionalBodyAsync(TextileJsonContext.Default.InitializeGitConnectionRequest);
            var strategy = body?.InitializationStrategy ?? None;
            if (strategy is not (None or PreferRemote or PreferWorkspace))
            {
                throw ApiException.BadRequest("InvalidRequest", $"initializationStrategy must be {None}, {PreferRemote} or {PreferWorkspace}.");
            }

            var id = FindUsable(store, workspaceId).WorkspaceId;
            void Effect() => Initialize(store, id, strategy, clock.GetUtcNow());
            if (operations.RespondsLater)
            {
                return operations.Run(context, OperationKind.InitializeGitConnection, id, Effect);
            }

            store.InTransaction(Effect);
            return Results.Ok(GetRequiredAction(store, id));
        });

        routes.MapGet($"{Root}/status", (string workspaceId, HttpContext context, Store store, Operations operations) =>
        {
            var value = context.Request.Query["includeFilesDetails"].ToString();
            var withFiles = value.Length > 0 && (bool.TryParse(value, out var parsed)
                ? parsed
                : throw ApiException.BadRequest("InvalidParameter", "includeFilesDetails must be true or false."));
            var connection = FindInitialized(store, workspaceId);
            var status = GetStatus(store, connection.WorkspaceId, withFiles);
            return operations.RespondsLater
                ? operations.Run(context, OperationKind.GetGitStatus, connection.WorkspaceId, format: withFiles ? WithFiles : null)
                : Results.Ok(status);
        });

        routes.MapPost($"{Root}/commitToGit", async (
            string workspaceId, HttpContext context, Store store, Operations operations, TextileClock clock) =>
        {
            var body = await context.Request.ReadBodyAsync(TextileJsonContext.Default.CommitToGitRequest);
            GitSync.Check(body);
            return Synchronize(OperationKind.CommitToGit, workspaceId, context, store, operations, clock,
                connection => GitSync.Commit(store, connection, body, clock.GetUtcNow()));
        });

        routes.MapPost($"{Root}/updateFromGit", async (
            string workspaceId, HttpContext context, Store store, Operations operations, TextileClock clock) =>
        {
            var body = await context.Request.ReadBodyAsync(TextileJsonContext.Default.UpdateFromGitRequest);
            GitSync.Check(body);
            return Synchronize(OperationKind.UpdateFromGit, workspaceId, context, store, operations, clock,
                connection => GitSync.Update(store, connection, body, clock.GetUtcNow()));
        });
    }

    /// <summary>What is left to do after a connection was initialized.</summary>
    public static InitializeGitConnectionResponse GetRequiredAction(Store store, string workspaceId)
    {
        var comparison = GitComparison.Of(store, Find(store, workspaceId));
        var action = comparison.Changes.Any(change => change.RemoteChange is not null) ? "UpdateFromGit"
            : comparison.Changes.Count > 0 ? "CommitToGit"
            : None;
        return new InitializeGitConnectionResponse(action, comparison.Connection.Head, comparison.RemoteHead);
    }

    /// <param name="format">The format of the operation that asked for the status.</param>
    public static GitStatusResponse GetStatus(Store store, string workspaceId, string? format) =>
        GetStatus(store, workspaceId, format == WithFiles);

    /// <summary>Checks the names that address a repository.</summary>
    public static GitRepository ReadRepository(GitProviderDetails? details)
    {
        if (details is null)
        {
            throw ApiException.BadRequest("InvalidRequest", "gitProviderDetails is required.");
        }

        var name = Name(details.RepositoryName, 128, "repositoryName");
        return details.GitProviderType switch
        {
            GitRepository.AzureDevOps when details.OwnerName is null && details.CustomDomainName is null => new GitRepository(
                GitRepository.AzureDevOps, Name(details.OrganizationName, 100, "organizationName"),
                Name(details.ProjectName, 100, "projectName"), null, name),
            GitRepository.GitHub when details.OrganizationName is null && details.ProjectName is null => new GitRepository(
                GitRepository.GitHub, Name(details.OwnerName, 100, "ownerName"), null,
                string.IsNullOrEmpty(details.CustomDomainName) ? null : Name(details.CustomDomainName, 100, "customDomainName"), name),
            GitRepository.AzureDevOps or GitRepository.GitHub =>
                throw ApiException.BadRequest("InvalidRequest", "AzureDevOps takes organizationName and projectName, GitHub takes ownerName and customDomainName."),
            _ => throw ApiException.BadRequest("InvalidRequest", "gitProviderType must be AzureDevOps or GitHub."),
        };
    }

    public static string ReadBranchName(GitProviderDetails details)
    {
        RequestReader.CheckLength(details.BranchName, 250, "branchName");
        return string.IsNullOrWhiteSpace(details.BranchName)
            ? throw ApiException.BadRequest("InvalidRequest", "branchName is required.")
            : details.BranchName;
    }

    public static string ReadDirectory(GitProviderDetails details)
    {
        var directory = details.DirectoryName ?? "";
        RequestReader.CheckLength(directory, 256, "directoryName");
        return directory.Trim('/').Split('/').All(part => part == part.Trim() && part is not ("." or ".."))
            && !directory.Contains("//", StringComparison.Ordinal)
            && directory.IndexOfAny([.. "\":<>\\*?|"]) < 0
            && !directory.Any(char.IsControl)
            ? directory
            : throw ApiException.BadRequest("InvalidRequest", $"'{directory}' is not a valid directoryName.");
    }

    private static IResult Synchronize(
        OperationKind kind, string workspaceId, HttpContext context, Store store, Operations operations, TextileClock clock,
        Action<GitConnection> synchronize)
    {
        var id = RequestReader.ParseId(workspaceId, "workspaceId");
        void Effect()
        {
            var connection = FindInitialized(store, id);
            if (store.IsGitBusy(id, clock.GetUtcNow()))
            {
                throw ApiException.Conflict("WorkspacePreviousOperationInProgress", "The previous Git operation of the workspace is still in progress.");
            }

            synchronize(connection);
        }

        if (operations.RespondsLater)
        {
            return operations.Run(context, kind, id, Effect);
        }

        store.InTransaction(Effect);
        return Results.Ok();
    }

    private static void Connect(Store store, string workspaceId, GitConnectRequest body)
    {
        var workspace = store.GetWorkspace(workspaceId);
        if (workspace.Type != "Workspace")
        {
            throw ApiException.BadRequest("WorkspaceNotSupported", "The specified workspace type doesn't support Git integration.");
        }

        if (store.FindGitConnection(workspaceId) is not null)
        {
            throw ApiException.Conflict("WorkspaceAlreadyConnectedToGit", "The workspace is already connected to Git.");
        }

        RequireCapacity(workspace);
        Items.RefuseField(body.ConnectionSettings, "connectionSettings", "connecting to Git");
        var repository = ReadRepository(body.GitProviderDetails);
        var details = body.GitProviderDetails!;
        if (details.DirectoryName is null)
        {
            throw ApiException.BadRequest("InvalidRequest", "directoryName is required. It can be empty.");
        }

        var directory = ReadDirectory(details);
        if (body.MyGitCredentials is null && repository.Provider == GitRepository.GitHub)
        {
            throw ApiException.BadRequest("InvalidRequest", "myGitCredentials is required for GitHub.");
        }

        var credentials = CheckCredentials(body.MyGitCredentials ?? new GitCredentials(Automatic, null), repository.Provider);
        if (credentials.Source == None)
        {
            throw ApiException.BadRequest("InvalidRequest", $"myGitCredentials.source must be {Automatic} or {Configured}.");
        }

        var branch = store.FindGitBranch(repository, ReadBranchName(details)) ?? throw ApiException.NotFound(
            "GitProviderResourceNotFound",
            $"textile has no branch '{details.BranchName}' in this repository. Add it with POST /_textile/git/branches.");
        store.SetGitConnection(new GitConnection(
            workspaceId, repository, branch.Name, directory, credentials.Source!, credentials.ConnectionId));
    }

    /// <summary>
    /// Decides which side has to take over the content of the other. A connection that is in sync already keeps
    /// its state.
    /// </summary>
    private static void Initialize(Store store, string workspaceId, string strategy, DateTimeOffset now)
    {
        var connection = FindUsable(store, workspaceId);
        if (connection.Head is not null)
        {
            return;
        }

        var (head, remote) = GitComparison.ReadRemote(store, connection);
        foreach (var item in store.ListItems(workspaceId, null, 0, int.MaxValue - 1).Rows)
        {
            if (remote.Find(other => other.Type == item.Type && other.Name.Equals(item.DisplayName, StringComparison.OrdinalIgnoreCase)) is not { } namesake
                || namesake.LogicalId == item.LogicalId)
            {
                continue;
            }

            if (item.LogicalId is not null)
            {
                throw ApiException.BadRequest(
                    "ConflictingLogicalIds",
                    $"Items with conflicting logical IDs detected: {item.Type} '{item.DisplayName}' has {item.LogicalId} in the workspace and {namesake.LogicalId} in Git.");
            }

            store.SetLogicalId(item.Id, namesake.LogicalId!);
        }

        var workspace = GitItems.FromWorkspace(store, workspaceId, [], remote);
        var fromRemote = workspace.Count == 0 && remote.Count > 0;
        var bases = new List<GitBase>();
        if (workspace.Count > 0 && remote.Count > 0)
        {
            fromRemote = strategy switch
            {
                PreferRemote => true,
                PreferWorkspace => false,
                _ => throw ApiException.BadRequest(
                    "MissingInitializationPolicy", "Both the workspace and Git have items. Set initializationStrategy to PreferRemote or PreferWorkspace."),
            };
            bases.AddRange(GitComparison.Match([], workspace, remote).Select(pair => pair.StartSync(fromRemote)).OfType<GitBase>());
        }

        store.SetGitBases(workspaceId, bases);
        connection = connection with { Initialized = true };
        if (!fromRemote || !GitComparison.Of(store, connection).Changes.Any())
        {
            connection = connection with { Head = head, SyncedAt = now };
        }

        store.SetGitConnection(connection);
    }

    private static GitStatusResponse GetStatus(Store store, string workspaceId, bool withFiles)
    {
        var comparison = GitComparison.Of(store, Find(store, workspaceId));
        return new GitStatusResponse(comparison.Connection.Head ?? "", comparison.RemoteHead, [.. comparison.Changes.Select(change =>
            new GitItemChange(
                new GitItemMetadata(new GitItemIdentifier(change.Workspace?.ItemId, change.LogicalId), change.Type, change.Name),
                change.WorkspaceChange, change.RemoteChange, change.ConflictType, withFiles ? change.ListFiles() : null))]);
    }

    private static GitConnectionResponse Describe(GitConnection? connection) => connection is null
        ? new GitConnectionResponse(null, null, "NotConnected", null)
        : new GitConnectionResponse(
            GitProviderDetails.From(connection.Repository, connection.Branch, connection.Directory),
            connection.Head is null ? null : new GitSyncDetails(connection.Head, TextileClock.Format(connection.SyncedAt!.Value)),
            connection.Initialized ? "ConnectedAndInitialized" : "Connected",
            "Full");

    private static GitCredentials CheckCredentials(GitCredentials credentials, string provider) => credentials.Source switch
    {
        Automatic when provider == GitRepository.GitHub =>
            throw ApiException.BadRequest("InvalidRequest", "Automatic credentials are not supported for GitHub."),
        Automatic or None => new GitCredentials(credentials.Source, null),
        Configured => new GitCredentials(Configured, RequestReader.ParseId(credentials.ConnectionId ?? "", "connectionId")),
        _ => throw ApiException.BadRequest("InvalidRequest", $"source must be {Automatic}, {Configured} or {None}."),
    };

    private static GitConnection Find(Store store, string workspaceId) =>
        store.FindGitConnection(RequestReader.ParseId(workspaceId, "workspaceId"))
        ?? throw ApiException.BadRequest("WorkspaceNotConnectedToGit", "The workspace is not connected to Git.");

    /// <summary>Finds a connection for a call that reads the repository.</summary>
    private static GitConnection FindUsable(Store store, string workspaceId)
    {
        var connection = Find(store, workspaceId);
        RequireCapacity(store.GetWorkspace(connection.WorkspaceId));
        return connection.Credentials != None
            ? connection
            : throw ApiException.BadRequest("GitCredentialsNotConfigured", "Git credentials are not configured. Set them with myGitCredentials.");
    }

    private static GitConnection FindInitialized(Store store, string workspaceId) =>
        FindUsable(store, workspaceId) is { Initialized: true } connection
            ? connection
            : throw ApiException.BadRequest(
                "GitConnectionNotInitialized", "The Git connection is not initialized. Call initializeConnection first.");

    private static void RequireCapacity(Workspace workspace)
    {
        if (workspace.CapacityId is null)
        {
            throw ApiException.BadRequest("WorkspaceHasNoCapacityAssigned", "The workspace has no capacity assigned.");
        }
    }

    private static string Name(string? value, int max, string field)
    {
        RequestReader.CheckLength(value, max, field);
        return !string.IsNullOrWhiteSpace(value) && !value.Contains('/') && !value.Any(char.IsControl)
            ? value
            : throw ApiException.BadRequest("InvalidRequest", $"{field} is required, and cannot contain a slash.");
    }
}
