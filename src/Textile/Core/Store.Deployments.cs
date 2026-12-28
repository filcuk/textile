using Microsoft.Data.Sqlite;

namespace Textile.Core;

/// <summary>Deployment pipelines, their history, and which items belong together.</summary>
public sealed partial class Store
{
    private const string DeploymentSchema = """
        CREATE TABLE pipelines (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL UNIQUE,
            display_name TEXT NOT NULL,
            description  TEXT NOT NULL
        );
        CREATE TABLE pipeline_stages (
            seq          INTEGER PRIMARY KEY AUTOINCREMENT,
            id           TEXT NOT NULL UNIQUE,
            pipeline_id  TEXT NOT NULL REFERENCES pipelines (id) ON DELETE CASCADE,
            position     INTEGER NOT NULL,
            display_name TEXT NOT NULL,
            description  TEXT NOT NULL,
            is_public    INTEGER NOT NULL,
            workspace_id TEXT UNIQUE REFERENCES workspaces (id)
        );
        CREATE INDEX pipeline_stages_pipeline ON pipeline_stages (pipeline_id);
        CREATE TABLE pipeline_roles (
            seq            INTEGER PRIMARY KEY AUTOINCREMENT,
            pipeline_id    TEXT NOT NULL REFERENCES pipelines (id) ON DELETE CASCADE,
            principal_id   TEXT NOT NULL,
            principal_type TEXT NOT NULL,
            UNIQUE (pipeline_id, principal_id)
        );
        -- The same item in two adjacent stages.
        CREATE TABLE item_pairs (
            earlier_id TEXT NOT NULL UNIQUE REFERENCES items (id) ON DELETE CASCADE,
            later_id   TEXT NOT NULL UNIQUE REFERENCES items (id) ON DELETE CASCADE
        );
        CREATE TABLE deployed_items (
            item_id     TEXT PRIMARY KEY REFERENCES items (id) ON DELETE CASCADE,
            deployed_at INTEGER NOT NULL
        );
        CREATE TABLE deployments (
            seq             INTEGER PRIMARY KEY AUTOINCREMENT,
            id              TEXT NOT NULL UNIQUE,
            pipeline_id     TEXT NOT NULL REFERENCES pipelines (id) ON DELETE CASCADE,
            source_stage_id TEXT NOT NULL,
            target_stage_id TEXT NOT NULL,
            note            TEXT,
            created_at      INTEGER NOT NULL,
            completes_at    INTEGER NOT NULL,
            failure_code    TEXT,
            failure_message TEXT
        );
        CREATE INDEX deployments_pipeline ON deployments (pipeline_id);
        -- The items may be gone by now.
        CREATE TABLE deployment_steps (
            seq           INTEGER PRIMARY KEY AUTOINCREMENT,
            deployment_id TEXT NOT NULL REFERENCES deployments (id) ON DELETE CASCADE,
            source_id     TEXT NOT NULL,
            source_name   TEXT NOT NULL,
            target_id     TEXT,
            target_name   TEXT,
            item_type     TEXT NOT NULL,
            difference    TEXT NOT NULL
        );
        CREATE INDEX deployment_steps_deployment ON deployment_steps (deployment_id);
        """;

    private const string PipelineColumns = "seq, id, display_name, description";
    private const string StageColumns = "seq, id, pipeline_id, position, display_name, description, is_public, workspace_id";
    private const string DeploymentColumns =
        "seq, id, pipeline_id, source_stage_id, target_stage_id, note, created_at, completes_at, failure_code, failure_message";

    public Page<DeploymentPipeline> ListPipelines(long after, int limit) => ReadPage(
        $"SELECT {PipelineColumns} FROM pipelines WHERE seq > $after ORDER BY seq LIMIT $limit",
        limit, ReadPipeline, ("$after", after), ("$limit", limit + 1L));

    public DeploymentPipeline GetPipeline(string id)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {PipelineColumns} FROM pipelines WHERE id = $id", ReadPipeline, ("$id", id))
                    .Select(row => row.Value).SingleOrDefault()
                ?? throw ApiException.NotFound("DeploymentPipelineNotFound", $"Deployment pipeline {id} was not found.");
        }
    }

    /// <summary>Adds a pipeline, with textile's user as its Admin.</summary>
    public void AddPipeline(DeploymentPipeline pipeline, IEnumerable<DeploymentStage> stages) => InTransaction(() =>
    {
        Execute("INSERT INTO pipelines (id, display_name, description) VALUES ($id, $name, $description)",
            ("$id", pipeline.Id), ("$name", pipeline.DisplayName), ("$description", pipeline.Description));
        foreach (var stage in stages)
        {
            Execute(
                """
                INSERT INTO pipeline_stages (id, pipeline_id, position, display_name, description, is_public)
                VALUES ($id, $pipeline, $position, $name, $description, $public)
                """,
                ("$id", stage.Id), ("$pipeline", pipeline.Id), ("$position", stage.Order), ("$name", stage.DisplayName),
                ("$description", stage.Description), ("$public", stage.IsPublic));
        }

        AddPipelineRole(pipeline.Id, WorkspaceRole.Caller);
    });

    public void UpdatePipeline(DeploymentPipeline pipeline)
    {
        lock (_gate)
        {
            Execute("UPDATE pipelines SET display_name = $name, description = $description WHERE id = $id",
                ("$id", pipeline.Id), ("$name", pipeline.DisplayName), ("$description", pipeline.Description));
        }
    }

    /// <summary>Deletes a pipeline. Its workspaces stay, but their items are no longer connected.</summary>
    public void DeletePipeline(string id) => InTransaction(() =>
    {
        foreach (var stage in ListStages(id).Where(stage => stage.WorkspaceId is not null))
        {
            AssignStage(stage, null);
        }

        Execute("DELETE FROM pipelines WHERE id = $id", ("$id", id));
    });

    public IReadOnlyList<DeploymentStage> ListStages(string pipelineId) => ListStages(pipelineId, 0, int.MaxValue - 1).Rows;

    public Page<DeploymentStage> ListStages(string pipelineId, long after, int limit)
    {
        lock (_gate)
        {
            GetPipeline(pipelineId);
            return ReadPage(
                $"SELECT {StageColumns} FROM pipeline_stages WHERE pipeline_id = $pipeline AND seq > $after ORDER BY seq LIMIT $limit",
                limit, ReadStage, ("$pipeline", pipelineId), ("$after", after), ("$limit", limit + 1L));
        }
    }

    public DeploymentStage GetStage(string pipelineId, string id) => ListStages(pipelineId).FirstOrDefault(stage => stage.Id == id)
        ?? throw ApiException.NotFound("DeploymentPipelineStageNotFound", $"Stage {id} was not found in the deployment pipeline.");

    /// <summary>The stage that a workspace is assigned to, in any pipeline.</summary>
    public DeploymentStage? FindStage(string workspaceId)
    {
        lock (_gate)
        {
            return ReadAll($"SELECT {StageColumns} FROM pipeline_stages WHERE workspace_id = $workspace", ReadStage, ("$workspace", workspaceId))
                .Select(row => row.Value).SingleOrDefault();
        }
    }

    public void UpdateStage(DeploymentStage stage)
    {
        lock (_gate)
        {
            Execute("UPDATE pipeline_stages SET display_name = $name, description = $description, is_public = $public WHERE id = $id",
                ("$id", stage.Id), ("$name", stage.DisplayName), ("$description", stage.Description), ("$public", stage.IsPublic));
        }
    }

    /// <summary>Changes the workspace of a stage. The items of the old one lose what connects them to other stages.</summary>
    public void AssignStage(DeploymentStage stage, string? workspaceId) => InTransaction(() =>
    {
        if (stage.WorkspaceId is not null)
        {
            const string Old = "(SELECT id FROM items WHERE workspace_id = $workspace)";
            Execute(
                $"DELETE FROM item_pairs WHERE earlier_id IN {Old} OR later_id IN {Old}; DELETE FROM deployed_items WHERE item_id IN {Old}",
                ("$workspace", stage.WorkspaceId));
        }

        Execute("UPDATE pipeline_stages SET workspace_id = $workspace WHERE id = $id", ("$id", stage.Id), ("$workspace", workspaceId));
    });

    public void AddItemPair(string earlierId, string laterId)
    {
        lock (_gate)
        {
            Execute("INSERT INTO item_pairs (earlier_id, later_id) VALUES ($earlier, $later)", ("$earlier", earlierId), ("$later", laterId));
        }
    }

    /// <summary>The ID of the same item in the next or the previous stage, or null if it has none there.</summary>
    public string? FindPairedItem(string itemId, bool next)
    {
        lock (_gate)
        {
            return Scalar(
                next ? "SELECT later_id FROM item_pairs WHERE earlier_id = $id" : "SELECT earlier_id FROM item_pairs WHERE later_id = $id",
                ("$id", itemId)) as string;
        }
    }

    public DateTimeOffset? FindDeploymentTime(string itemId)
    {
        lock (_gate)
        {
            return Scalar("SELECT deployed_at FROM deployed_items WHERE item_id = $id", ("$id", itemId)) is long ticks
                ? new DateTimeOffset(ticks, TimeSpan.Zero)
                : null;
        }
    }

    public void SetDeploymentTime(string itemId, DateTimeOffset time)
    {
        lock (_gate)
        {
            Execute("INSERT OR REPLACE INTO deployed_items (item_id, deployed_at) VALUES ($id, $time)", ("$id", itemId), ("$time", time.UtcTicks));
        }
    }

    public Page<WorkspaceRole> ListPipelineRoles(string pipelineId, long after, int limit)
    {
        lock (_gate)
        {
            GetPipeline(pipelineId);
            return ReadPage(
                "SELECT seq, principal_id, principal_type FROM pipeline_roles WHERE pipeline_id = $pipeline AND seq > $after ORDER BY seq LIMIT $limit",
                limit, row => new WorkspaceRole(row.GetString(1), row.GetString(2), WorkspaceRole.Admin),
                ("$pipeline", pipelineId), ("$after", after), ("$limit", limit + 1L));
        }
    }

    /// <summary>Makes a principal an Admin of a pipeline, which is the only role there. Returns false if it was one.</summary>
    public bool AddPipelineRole(string pipelineId, WorkspaceRole role)
    {
        lock (_gate)
        {
            return Scalar(
                """
                INSERT INTO pipeline_roles (pipeline_id, principal_id, principal_type) VALUES ($pipeline, $principal, $type)
                ON CONFLICT DO NOTHING RETURNING seq
                """,
                ("$pipeline", pipelineId), ("$principal", role.PrincipalId), ("$type", role.PrincipalType)) is not null;
        }
    }

    public void DeletePipelineRole(string pipelineId, string principalId)
    {
        lock (_gate)
        {
            Execute("DELETE FROM pipeline_roles WHERE pipeline_id = $pipeline AND principal_id = $principal",
                ("$pipeline", pipelineId), ("$principal", principalId));
        }
    }

    public void AddDeployment(Deployment deployment) => InTransaction(() =>
    {
        Execute(
            """
            INSERT INTO deployments (id, pipeline_id, source_stage_id, target_stage_id, note, created_at, completes_at, failure_code, failure_message)
            VALUES ($id, $pipeline, $source, $target, $note, $created, $completes, $code, $message)
            """,
            ("$id", deployment.Id), ("$pipeline", deployment.PipelineId), ("$source", deployment.SourceStageId),
            ("$target", deployment.TargetStageId), ("$note", deployment.Note), ("$created", deployment.CreatedAt.UtcTicks),
            ("$completes", deployment.CompletesAt.UtcTicks), ("$code", deployment.Failure?.Code), ("$message", deployment.Failure?.Message));
        foreach (var step in deployment.Steps)
        {
            Execute(
                """
                INSERT INTO deployment_steps (deployment_id, source_id, source_name, target_id, target_name, item_type, difference)
                VALUES ($deployment, $source, $sourceName, $target, $targetName, $type, $difference)
                """,
                ("$deployment", deployment.Id), ("$source", step.SourceId), ("$sourceName", step.SourceName), ("$target", step.TargetId),
                ("$targetName", step.TargetName), ("$type", step.ItemType), ("$difference", step.Difference));
        }
    });

    public Page<Deployment> ListDeployments(string pipelineId, long after, int limit)
    {
        lock (_gate)
        {
            GetPipeline(pipelineId);
            var page = ReadPage(
                $"SELECT {DeploymentColumns} FROM deployments WHERE pipeline_id = $pipeline AND seq > $after ORDER BY seq LIMIT $limit",
                limit, ReadDeployment, ("$pipeline", pipelineId), ("$after", after), ("$limit", limit + 1L));
            return page with { Rows = [.. page.Rows.Select(AddSteps)] };
        }
    }

    public Deployment GetDeployment(string pipelineId, string id)
    {
        lock (_gate)
        {
            GetPipeline(pipelineId);
            return ReadAll(
                    $"SELECT {DeploymentColumns} FROM deployments WHERE pipeline_id = $pipeline AND id = $id",
                    ReadDeployment, ("$pipeline", pipelineId), ("$id", id))
                    .Select(row => AddSteps(row.Value)).SingleOrDefault()
                ?? throw ApiException.NotFound("DeploymentPipelineOperationNotFound", $"Operation {id} was not found in the deployment pipeline.");
        }
    }

    public bool IsDeploying(string pipelineId, DateTimeOffset now)
    {
        lock (_gate)
        {
            return Scalar("SELECT 1 FROM deployments WHERE pipeline_id = $pipeline AND completes_at > $now LIMIT 1",
                ("$pipeline", pipelineId), ("$now", now.UtcTicks)) is not null;
        }
    }

    private Deployment AddSteps(Deployment deployment) => deployment with
    {
        Steps =
        [
            .. ReadAll(
                """
                SELECT seq, source_id, source_name, target_id, target_name, item_type, difference
                FROM deployment_steps WHERE deployment_id = $id ORDER BY seq
                """,
                row => new DeploymentStep(
                    row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
                    row.IsDBNull(4) ? null : row.GetString(4), row.GetString(5), row.GetString(6)),
                ("$id", deployment.Id)).Select(row => row.Value),
        ],
    };

    private static DeploymentPipeline ReadPipeline(SqliteDataReader row) => new(row.GetString(1), row.GetString(2), row.GetString(3));

    private static DeploymentStage ReadStage(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetInt32(3), row.GetString(4), row.GetString(5), row.GetBoolean(6),
        row.IsDBNull(7) ? null : row.GetString(7));

    private static Deployment ReadDeployment(SqliteDataReader row) => new(
        row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5),
        ReadTime(row, 6), ReadTime(row, 7), ReadFailure(row, 8), []);
}
