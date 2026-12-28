# API coverage

Every address that textile answers. Anything else returns `501` with `TextileNotEmulated`. An automated test keeps this table equal to the server.

- **Specification**: whether Microsoft's published specification describes the call. If so, the automated tests check every response they receive against it. See [specs](specs/).
- **fabric-tools**: whether [fabric-tools](https://github.com/filcuk/fabric-tools) uses the call. All of its Fabric and Power BI calls are covered.

A listed call can still refuse some options with `501`. The [README](README.md#what-is-emulated) lists the known limits.

## Fabric

`{typed}` stands for `dataPipelines`, `dataflows`, `environments`, `lakehouses`, `notebooks`, `orgApps`, `reports`, `semanticModels`, `userDataFunctions` and `variableLibraries`.

| Method | Path | Specification | fabric-tools |
|---|---|---|---|
| GET | `/v1/capacities` | Yes | No |
| GET | `/v1/capacities/{capacityId}` | Yes | No |
| GET | `/v1/workspaces` | Yes | Yes |
| POST | `/v1/workspaces` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}` | Yes | Yes |
| PATCH | `/v1/workspaces/{workspaceId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/assignToCapacity` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/unassignFromCapacity` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/roleAssignments` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/roleAssignments` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/roleAssignments/{workspaceRoleAssignmentId}` | Yes | No |
| PATCH | `/v1/workspaces/{workspaceId}/roleAssignments/{workspaceRoleAssignmentId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}/roleAssignments/{workspaceRoleAssignmentId}` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/folders` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/folders` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/folders/{folderId}` | Yes | No |
| PATCH | `/v1/workspaces/{workspaceId}/folders/{folderId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}/folders/{folderId}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/folders/{folderId}/move` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/move` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/items/bulkMove` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/items` | Yes | Yes |
| POST | `/v1/workspaces/{workspaceId}/items` | Yes | Yes |
| GET | `/v1/workspaces/{workspaceId}/items/{itemId}` | Yes | Yes |
| PATCH | `/v1/workspaces/{workspaceId}/items/{itemId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}/items/{itemId}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/getDefinition` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/updateDefinition` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/{typed}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/{typed}` | Yes | User data functions |
| GET | `/v1/workspaces/{workspaceId}/{typed}/{itemId}` | Yes | User data functions |
| PATCH | `/v1/workspaces/{workspaceId}/{typed}/{itemId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}/{typed}/{itemId}` | Yes | Yes |
| POST | `/v1/workspaces/{workspaceId}/{typed}/{itemId}/getDefinition` | Yes | Yes |
| POST | `/v1/workspaces/{workspaceId}/{typed}/{itemId}/updateDefinition` | Yes | Yes |
| GET | `/v1/workspaces/{workspaceId}/git/connection` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/git/connect` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/git/disconnect` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/git/myGitCredentials` | Yes | No |
| PATCH | `/v1/workspaces/{workspaceId}/git/myGitCredentials` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/git/initializeConnection` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/git/status` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/git/commitToGit` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/git/updateFromGit` | Yes | No |
| GET | `/v1/deploymentPipelines` | Yes | No |
| POST | `/v1/deploymentPipelines` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}` | Yes | No |
| PATCH | `/v1/deploymentPipelines/{deploymentPipelineId}` | Yes | No |
| DELETE | `/v1/deploymentPipelines/{deploymentPipelineId}` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}/roleAssignments` | Yes | No |
| POST | `/v1/deploymentPipelines/{deploymentPipelineId}/roleAssignments` | Yes | No |
| DELETE | `/v1/deploymentPipelines/{deploymentPipelineId}/roleAssignments/{principalId}` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}/stages` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}/stages/{stageId}` | Yes | No |
| PATCH | `/v1/deploymentPipelines/{deploymentPipelineId}/stages/{stageId}` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}/stages/{stageId}/items` | Yes | No |
| POST | `/v1/deploymentPipelines/{deploymentPipelineId}/stages/{stageId}/assignWorkspace` | Yes | No |
| POST | `/v1/deploymentPipelines/{deploymentPipelineId}/stages/{stageId}/unassignWorkspace` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}/operations` | Yes | No |
| GET | `/v1/deploymentPipelines/{deploymentPipelineId}/operations/{operationId}` | Yes | No |
| POST | `/v1/deploymentPipelines/{deploymentPipelineId}/deploy` | Yes | No |
| GET | `/v1/operations/{operationId}` | Yes | Yes |
| GET | `/v1/operations/{operationId}/result` | Yes | Yes |
| GET | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/instances` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/instances` | No | No |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/instances` | Yes | Yes |
| GET | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/instances/{jobInstanceId}` | Yes | Yes |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/instances/{jobInstanceId}/cancel` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/instances` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/instances` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/instances/{jobInstanceId}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/notebooks/{itemId}/jobs/execute/instances` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/notebooks/{itemId}/jobs/execute/instances/{jobInstanceId}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/dataflows/{itemId}/jobs/execute/instances` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/dataflows/{itemId}/jobs/applyChanges/instances` | Yes | Yes |
| GET | `/v1/workspaces/{workspaceId}/lakehouses/{itemId}/tables` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/lakehouses/{itemId}/jobs/tableMaintenance/instances` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/lakehouses/{itemId}/jobs/instances` | No | No |
| GET | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/schedules` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/schedules` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/schedules/{scheduleId}` | Yes | No |
| PATCH | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/schedules/{scheduleId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/schedules/{scheduleId}` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/schedules` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/schedules` | Yes | No |
| GET | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/schedules/{scheduleId}` | Yes | No |
| PATCH | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/schedules/{scheduleId}` | Yes | No |
| DELETE | `/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute/schedules/{scheduleId}` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/dataflows/{itemId}/jobs/execute/schedules` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/dataflows/{itemId}/jobs/applyChanges/schedules` | Yes | No |
| POST | `/v1/workspaces/{workspaceId}/datapipelines/pipelineruns/{jobInstanceId}/queryactivityruns` | No | Yes |

The last one is described in Microsoft's documentation, but not in the specification. `POST .../jobs/instances?jobType=` is an older form. Of the lakehouse addresses, those for loading tables, Livy sessions, materialized views and semantic views are not emulated, and neither are the `sqlEndpoints` addresses. Of the Git addresses, `connectionSettings` and `workspaceRelations` are not emulated. Deploying with a deployment plan is not emulated either.

## Power BI

Addresses without `groups` are for My workspace.

| Method | Path | Specification | fabric-tools |
|---|---|---|---|
| GET | `/v1.0/myorg/groups` | Yes | No |
| POST | `/v1.0/myorg/groups` | Yes | No |
| GET | `/v1.0/myorg/groups/{groupId}` | Yes | Yes |
| PATCH | `/v1.0/myorg/groups/{groupId}` | Yes | No |
| DELETE | `/v1.0/myorg/groups/{groupId}` | Yes | No |
| GET | `/v1.0/myorg/groups/{groupId}/datasets` | Yes | No |
| GET | `/v1.0/myorg/groups/{groupId}/datasets/{datasetId}` | Yes | No |
| DELETE | `/v1.0/myorg/groups/{groupId}/datasets/{datasetId}` | Yes | No |
| GET | `/v1.0/myorg/groups/{groupId}/datasets/{datasetId}/refreshes` | Yes | Yes |
| POST | `/v1.0/myorg/groups/{groupId}/datasets/{datasetId}/refreshes` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/datasets/{datasetId}/refreshes/{refreshId}` | Yes | No |
| DELETE | `/v1.0/myorg/groups/{groupId}/datasets/{datasetId}/refreshes/{refreshId}` | Yes | No |
| GET | `/v1.0/myorg/groups/{groupId}/reports` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/reports/{reportId}` | Yes | Yes |
| DELETE | `/v1.0/myorg/groups/{groupId}/reports/{reportId}` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/reports/{reportId}/Export` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/imports` | Yes | No |
| POST | `/v1.0/myorg/groups/{groupId}/imports` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/imports/{importId}` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/dataflows` | Yes | Yes |
| GET | `/v1.0/myorg/groups/{groupId}/dataflows/{dataflowId}` | Yes | Yes |
| DELETE | `/v1.0/myorg/groups/{groupId}/dataflows/{dataflowId}` | Yes | Yes |
| GET | `/v1.0/myorg/datasets` | Yes | No |
| GET | `/v1.0/myorg/datasets/{datasetId}` | Yes | No |
| DELETE | `/v1.0/myorg/datasets/{datasetId}` | Yes | No |
| GET | `/v1.0/myorg/datasets/{datasetId}/refreshes` | Yes | No |
| POST | `/v1.0/myorg/datasets/{datasetId}/refreshes` | Yes | No |
| GET | `/v1.0/myorg/datasets/{datasetId}/refreshes/{refreshId}` | Yes | No |
| DELETE | `/v1.0/myorg/datasets/{datasetId}/refreshes/{refreshId}` | Yes | No |
| GET | `/v1.0/myorg/reports` | Yes | No |
| GET | `/v1.0/myorg/reports/{reportId}` | Yes | Yes |
| DELETE | `/v1.0/myorg/reports/{reportId}` | Yes | No |
| GET | `/v1.0/myorg/reports/{reportId}/Export` | Yes | No |
| GET | `/v1.0/myorg/imports` | Yes | No |
| POST | `/v1.0/myorg/imports` | Yes | No |
| GET | `/v1.0/myorg/imports/{importId}` | Yes | No |

## OneLake

These are calls of the Azure Data Lake Storage API. The first part of `path` is the item. The Fabric specification does not contain them, so they are tested with Microsoft's client library instead.

| Method | Path | Specification | fabric-tools |
|---|---|---|---|
| GET | `/onelake/{workspace}` | No | No |
| HEAD | `/onelake/{workspace}` | No | No |
| GET | `/onelake/{workspace}/{**path}` | No | No |
| HEAD | `/onelake/{workspace}/{**path}` | No | No |
| PUT | `/onelake/{workspace}/{**path}` | No | No |
| PATCH | `/onelake/{workspace}/{**path}` | No | No |
| DELETE | `/onelake/{workspace}/{**path}` | No | No |

## XMLA

| Method | Path | Specification | fabric-tools |
|---|---|---|---|
| POST | `/xmla/{workspaceId}` | No | Yes |

Limited to semantic model role members, and tested with Microsoft's client library.
