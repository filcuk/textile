# Design

These are the agreed decisions. Most are not implemented yet; see [TODO.md](TODO.md).

- **One store behind both APIs.** A report deployed through Fabric also appears in the Power BI list.
- **HTTP is the public interface.** Everything, including the test controls under `/_textile/`, must be usable from any language.
- **Fail loudly.** A route or method textile does not support returns `501` with `TextileNotEmulated`, in the error shape of the API being called. Known limits return explicit errors.
- **Local only.** The server binds to loopback unless `--listen` says otherwise, which containers need. HTTPS is opt-in, on a second port, with the .NET development certificate or a given one. textile never creates or trusts certificates itself.
- **Fake sign-in.** Any non-empty bearer token is accepted; a missing one returns `401`. XMLA is the exception, because clients send no token over plain HTTP. Tokens are never logged or stored.
- **Controllable time.** Long-running operations and jobs follow a test clock, and finish instantly by default.
- **Nothing really executes.** Notebook, pipeline, dataflow and refresh runs are simulated.
- **Failures on request.** Nothing fails by chance. Tests ask for a failure, and it applies a fixed number of times. Simulated delays use real time, because clients measure their timeouts that way.
- **Private request log.** Calls are kept in memory without headers or bodies.
- **Own model converter.** Microsoft's `Microsoft.AnalysisServices` can convert between TMDL and TMSL, but its licence does not suit a program that others redistribute. textile has its own converter, and only the tests use the library, as the reference.
- **SQLite storage.** In memory by default, or in a file when requested.

## Contract checks

`specs/` holds Microsoft's published specifications at fixed commits, cut down to the calls textile emulates. The test client checks every response against them: status, headers, required and unknown properties, types, formats and enum values. Nulls are allowed for optional properties, because Microsoft's own examples send them. The Power BI specification does not describe errors, so those are only covered by the tests themselves.

## Fidelity

Each emulated behaviour is labelled with its evidence:

| Label | Meaning |
|---|---|
| `spec` | Microsoft's published API specification |
| `docs` | Microsoft's documentation |
| `reference` | Observed in another emulator |
| `assumed` | Best guess, to be checked |
| `recorded` | Captured from a real tenant |

The checks that `assumed` behaviours need against real Fabric are scripted in `tests/fabric/`; those still missing are listed in [TODO.md](TODO.md#milestone-3-checks-against-real-fabric). Once an answer is recorded, CI compares textile with it, and the behaviour becomes `recorded`.

| Behaviour | Evidence |
|---|---|
| Workspace and item response fields; `201` on create, with `Location` for workspaces | `spec` |
| Paging fields, omitted on the last page | `spec` |
| Error body shape and the names `ItemNotFound`, `InvalidItemType`, `FolderNotFound`, `DomainNotFound`, `ItemDisplayNameAlreadyInUse` | `spec` |
| HTTP statuses for named errors; `WorkspaceNotFound`, `WorkspaceNameAlreadyExists`, `InvalidRequest` | `reference` |
| Page size of 100 | `reference` |
| Item names are unique per type and ignore case, including reports and semantic models | `assumed` |
| `401` bodies, and `InvalidParameter` for malformed IDs and paging tokens | `assumed` |
| Capacity and role assignment fields, `202` without a body for assigning a capacity, and that the last admin stays | `spec` |
| `CapacityNotFound` and `InvalidCapacityState`, which other calls document, also for assigning a capacity | `assumed` |
| Only workspaces without Fabric items can leave their capacity; which types count as Power BI items, and the error | Rule: `spec`; rest: `assumed` |
| Assigning the same capacity again, or unassigning a workspace without one, succeeds | `assumed` |
| Folder calls, their error codes, `recursive` and `rootFolderId`; moving up to 50 items at once, all or none | `spec` |
| Folder names: length, forbidden characters and reserved names; at most 10 levels | `docs` |
| Folder names ignore case; statuses of folder errors | `assumed` |
| Item names stay unique within the whole workspace, whatever their folder | `docs` for reports, otherwise `assumed` |
| Moving something to where it already is succeeds | `assumed` |
| Every kind can be created in a folder. Microsoft's documentation excludes Gen2 dataflows, but the specification does not | `assumed` |
| `WorkspaceNotSupported` for folders in My workspace; Gen1 dataflows cannot be imported into a folder | `assumed` |
| Lakehouse properties, which only its own addresses return, and not on create; `enableSchemas` only as `true`, and not with a definition | `spec` |
| Definition parts and format of a lakehouse; `dbo` as default schema; characters and length of its name | `docs` |
| Contents of the default definition of a lakehouse without schemas; `InvalidRequest` for its name and payload | `assumed` |
| A lakehouse can neither gain nor lose schemas after creation | Gaining: `docs`; losing, and the error: `assumed` |
| A SQL endpoint has the name of its lakehouse and is deleted with it | `docs` |
| It is also renamed and moved with it, and listed among the moved items | `assumed` |
| `CannotMoveChildOnly` for moving only the SQL endpoint | `spec` |
| `OperationNotSupportedForItem` for renaming or deleting only the SQL endpoint | `assumed` |
| Address and `executionData` of table maintenance | `spec` |
| `InvalidRequest` at once for invalid table maintenance settings | `assumed` |
| OneLake addresses by name or ID; fixed folders of an item; ignored headers and `x-ms-rejected-headers`; `$superuser` and `---------` | `docs` |
| Calls, headers and error codes of files | `docs` of Azure Storage; tested with Microsoft's client library |
| `ArtifactNotFound` and `OperationNotAllowedOnThePath` | Reported by users of OneLake; when they apply is partly `assumed` |
| `WorkspaceNotFound`, `UnsupportedQueryParameter` for access control calls, and `NoAuthenticationInformation` | `assumed` |
| Names of workspaces and items ignore case, those of files do not | `assumed` |
| Listings write names or IDs as the caller did, with the contents of a folder right after it | `assumed` |
| Which error answers a rename onto something that exists, or a file where a folder is expected | `assumed` |
| Files can be renamed into another lakehouse | `assumed` |
| Appending below the current length of a file returns `InvalidFlushPosition` | `assumed` |
| Table fields, `maxResults` from 1 to 100, and entries in `data` instead of `value` | `spec` |
| `UnsupportedOperationForSchemasEnabledLakehouse` for listing tables; `delta` as format | `docs` |
| A table is a folder directly in `Tables` with a `_delta_log`, found at once and listed in order of creation; `InvalidParameter` for `maxResults` | `assumed` |
| Git connection, credentials and status: fields, values, most error codes, and `202` or `200` | `spec` |
| `GitCredentialsNotConfigured`; which side is synced first, and that two filled sides need a strategy | `docs` |
| With `PreferRemote`, items that are only in the workspace count as deleted in Git; with `PreferWorkspace`, the other way round | Derived from `docs`, otherwise `assumed` |
| `initializeConnection` leaves out `workspaceHead`, and the status has an empty one, until the workspace is updated from Git | Null: `spec`; empty: `assumed` |
| Initializing again only reports what is left to do, once the workspace is synced to a commit | `assumed` |
| Items match by `logicalId`. When connecting, items of the same type and name get the one from Git, or are refused if they have another | `docs`; code `ConflictingLogicalIds`: `assumed` |
| Outside of connecting, new items of the same type and name on both sides are a conflict | `assumed` |
| Item directories: `<name>.<type>`, workspace folders above them, `.platform`; a renamed directory is no change; empty folders are left out | `docs` |
| Characters that a directory name cannot have become HTML numbers. Another page says that the logical ID is used instead | `docs`, contradictory |
| In Git, a report names a model of the same workspace by its path; models are stored as `TMDL` and notebooks as source | `docs`; that other models keep `byConnection`: `assumed` |
| When connecting, line breaks and the layout of JSON make no difference | `assumed` |
| Requests for committing and updating, `WorkspaceHeadMismatch`, `WorkspacePreviousOperationInProgress`, `MissingDependency`, `PotentialDuplicateDisplayNameAndType`, `DependencyDeletionFailed` | `spec` |
| `NoChangesToCommit`, `CommitFailedDueToIncomingChanges`, `DuplicateDisplayNameAndType`; a commit replaces everything in an item directory and nothing outside | `docs` |
| Items get a `logicalId` when they are first committed | `docs` |
| Codes `UnresolvedConflicts` and `OverrideItemsNotAllowed`; only updates that change or delete an existing item need `allowOverrideItems` | `assumed`, from a comment in Microsoft's sample |
| With `PreferWorkspace`, items in conflict stay as they are and become uncommitted changes | `docs` |
| `remoteCommitHash` must be the latest commit; every missing `workspaceHead` is refused once there is one | First: `assumed`; second: `spec` |
| Errors of commit and update are sent immediately; the finished operations have no result | `assumed` |
| Default commit message, and `ItemNotFound` for an unknown item | `assumed` |
| A directory name that is in use is replaced by the logical ID | `docs` |
| A model cannot be deleted by an update while a report in any workspace still uses it | `assumed` |
| Types without Git integration are ignored | `docs` |
| `GitProviderResourceNotFound`, `GitConnectionNotInitialized`, `CorruptedPayload` for a broken repository, and `InvalidRequest` for invalid connections | `assumed` |
| GitHub needs configured credentials | `spec` |
| A missing connection is reported before a missing capacity | `assumed` |
| Deployment pipelines: fields, statuses, adjacent stages, backwards only into an empty stage, 300 items, `createdWorkspaceDetails`, and `202` with `deployment-id` | `spec` |
| 2 to 10 stages; assigned workspaces need a capacity, are in one stage only and cannot be deleted; pairs come from deploying, or from type and name when assigning | `docs` |
| Names ignore case when pairing; a workspace that a deployment creates is also paired with the stage after it | `assumed` |
| Unassigning a workspace removes its pairs and deployment times. Entries in the history of the pipeline stay | First: `docs`; second: `assumed` |
| Deploying renames and moves the paired item, and creates missing folders | `docs`; that it copies the description: `assumed` |
| A name that an unpaired item in the target already has fails the deployment | `docs` for Power BI items; for others, one page describes two items with that name, which Fabric does not allow otherwise |
| Reports are bound to the paired model, also across pipelines with as many stages; a missing one fails the deployment | `docs`; code `MissingDependency`: `assumed` |
| Role members of a model are not deployed | `docs` |
| Backwards deployment takes no list of items | `docs`; that a workspace without items counts as empty: `assumed` |
| All other error codes of deployment pipelines, and that they are sent immediately. Users report codes such as `ALM_InvalidRequest_PipelineStageNotFound` | `assumed` |
| Texts of deployment steps, such as `DatasetDeployment`; IDs of role assignments; only `id` and `type` for principals | From Microsoft's examples; for other item types `assumed` |
| Deploying nothing is refused; an empty list of items means all; notes are never truncated; several pipelines can have the same name | `assumed` |
| Types that cannot be deployed are ignored | `docs`, which only lists the supported ones |
| A role assignment has the ID of its principal | From Microsoft's examples |
| `RoleAssignmentNotFound`, `PrincipalAlreadyHasWorkspaceRolePermissions`, and `InvalidRequest` for the last admin | `assumed` |
| Creating a report or semantic model without a definition returns `InvalidRequest` | `assumed` |
| Default notebook, and which parts a simple user data function has | `docs` |
| Default definitions of the other kinds; a default dataflow is named after the item | `assumed` |
| Definition formats, their defaults and required parts | `docs` |
| Layout of `fabricGitSource` notebooks | Taken from notebooks that Fabric exported to public Git repositories |
| `ipynb` cell IDs and `kernelspec` of a converted notebook, file names and languages of Scala and R notebooks | `assumed` |
| `.platform` is always returned, and only applied on update with `updateMetadata=true` | `docs` |
| Operation headers; `Location` moves to the result when finished | `docs` |
| `percentComplete` is null while running; updates have an empty result | `reference` |
| `CorruptedPayload` for structurally invalid definitions, sent immediately instead of as a failed operation | `assumed` |
| Generated `.platform` contents, with an all-zero `logicalId` when none is known | `assumed` |
| On create, the request's name wins over `.platform`; its description and `logicalId` fill gaps | `assumed` |
| Reports without a requested format are returned as stored | `assumed` |
| Reports must use `byConnection` with the ID of an existing model | `assumed` |
| Deleting a semantic model deletes the reports bound to it, in every workspace | `assumed` |
| Job URLs, both `jobs/{type}/instances` and `jobs/instances?jobType=`; instance fields, statuses and `Location` | `spec` |
| `applyChanges` starts a job instance, so it finishes as `Completed` | `spec` |
| Job types `RunNotebook`, `Pipeline`, `Refresh` and `Publish` | `docs` |
| Job type `ApplyChanges`; typed `execute` URLs report `Pipeline` or `Refresh`; job type names ignore case | `assumed` |
| Schedule fields, value ranges and `ScheduleExceedsLimit`; a past start time runs a job at once | `spec` |
| At most 20 schedules per item, across job types; `ScheduleNotFound` | `assumed` |
| `Cron` schedules count from the start time; changing a schedule never runs missed jobs, even with a past start time | `assumed` |
| Scheduled times that a clock change skips run an hour later | `assumed` |
| `beta` on the notebook addresses, `ComputeTypeMismatch`, and `Execute` as their job type | `spec` |
| Kernel names that tell the engine of a notebook | `assumed` |
| `FeatureNotAvailable` for `parameters` where not supported | `spec` |
| `parameters` work for notebooks and pipelines, not for dataflows | `assumed` |
| Activity runs are a bare array with the documented fields | `docs` |
| `lastUpdatedAfter` and `lastUpdatedBefore` are required | `assumed` |
| `JobInstanceNotFound` | `reference` |
| `409` for `JobAlreadyCompleted`; cancelling takes effect at once | `assumed` |
| Only dataflow jobs are `Deduped`, per job type; notebooks and pipelines may overlap | `assumed` |
| Broken activity dependencies return `InvalidPipeline` when the run starts | `assumed` |
| Activities that never run are left out of activity runs | `assumed` |
| Job lists are oldest first and never trimmed | `assumed` |
| Power BI response fields, list shape, `202` for imports and refreshes, refresh headers | `spec` |
| `nameConflict` values per file type, `Ignore` as default, `skipReport` only as `true` | `docs` |
| A running refresh is `Unknown` without an end time; history is newest first, 60 entries by default | `docs` |
| `DuplicatePackageFoundError`, `DuplicatePackageNotFoundError`, `RequestedFileIsEncryptedOrCorrupted`, `PowerBIEntityNotFound` and their statuses | `assumed` |
| `GroupNotAccessible` for My workspace, from how `fabric-tools` handles it; its `403` status | `assumed` |
| Invalid uploads are refused at once instead of as a failed import | `assumed` |
| Import results list reports and datasets, but not dataflows, which the specification does not mention | `spec` |
| `.pbix` files contain a `DataModel` entry, or a `Connections` entry naming a model ID | `assumed` |
| Overwriting a `.pbix` replaces the model of that name and the report bound to it, keeping their IDs | `assumed` |
| A `.pbix` with a live connection cannot be exported with `IncludeModel` | `assumed` |
| The Power BI list shows only Gen1 dataflows, and Fabric shows none of them | `assumed` |
| A generated unique dataflow name ends in ` (1)` | `assumed` |
| A second refresh of the same model during a running one returns `400` | `assumed` |
| Enhanced refresh options, their defaults, and that it needs a capacity and excludes `notifyOption` | `docs` |
| Refresh details with `202` while running, and their fields; `Unknown` as status, with the real one in `extendedStatus` | `spec` |
| Only enhanced refreshes can be cancelled; history then says `Cancelled` | `docs` |
| The details of a cancelled refresh say `Unknown`, because the specification has no other value | `assumed` |
| A failed enhanced refresh has used all its retries | `assumed` |
| Errors for invalid refresh options, and for cancelling a finished refresh | `assumed` |
| Group filters ignore case; My workspace is not listed | `assumed` |
| Only the name of a group can be changed without a capacity | `docs` |
| Dataset fields; a dataset with roles requires an effective identity | `assumed` |
| Addresses without a group only find items in My workspace | `spec` |
| My workspace cannot contain dataflows | `assumed` |
| An `.xlsx` creates a model and a report with its name | `assumed` |
| `429` with `RequestBlocked` and `Retry-After` in seconds | `docs` |
| Failed operations carry an `error`, and failed jobs a `failureReason`, in the error shape | `spec` |
| A failed operation has no `percentComplete` or `Location`, and its result returns `OperationNotComplete` | `assumed` |
| Failed imports carry `error` with a code and details; failed refreshes carry `serviceExceptionJson` | `spec` |
| `errorDescription` in `serviceExceptionJson`, as `fabric-tools` reads it | `assumed` |
| In a failed pipeline run, only the last activity fails, with `failureType` `UserError` | `assumed` |
| XMLA messages for loading a model and changing role members | Tested with Microsoft's client library |
| How roles and members are written in TMDL and TMSL | Tested with Microsoft's serializers |
| Layout of converted semantic models, in both directions | Tested with Microsoft's serializers |
| Converted models have line breaks without carriage returns, and several lines of text as a list in TMSL | `assumed` |
| `definition.pbism` and other parts stay unchanged when a model is converted | `assumed` |
| Redeploying a model keeps the members of roles that remain, and adds those in the definition | `assumed` |
| Members changed over XMLA do not appear in the definition | `assumed` |
| Only `AzureAD` members are accepted, and each name once per role | `assumed` |
| XMLA errors are SOAP faults with status 200; their texts are textile's own | `assumed` |

## Simplifications

- Every caller is the same user, whatever its token says. That user is Admin of each new workspace. Roles are stored, but no call is refused because of them.
- There is no directory, so any principal ID can get a role. Only textile's own user has a name.
- A capacity is assigned at once. Items do not need one, and an inactive capacity only refuses new workspaces.
- A SQL endpoint is ready at once. Its server name ends in `.textile.invalid`, which can never be a real one.
- The OneLake paths of a lakehouse point at textile, like the Power BI addresses. The `location` of a table is an `abfss` address, which textile cannot serve, so its server name ends in `.textile.invalid`.
- The contents of a `_delta_log` are not read, so a table with a broken one is listed too.
- OneLake has one address for the Data Lake and Blob APIs. Reading returns the headers of both, because Microsoft's Data Lake libraries read through the Blob API. Errors use the codes of the Blob API for requests that accept XML.
- The fixed folders of a lakehouse always have the same date. Folders on the way to a new file are created with it.
- `x-ms-content-crc64` is not verified, and `x-ms-acl` always grants everything to the owner.
- Listing a workspace in OneLake shows its lakehouses only.
- Table maintenance succeeds even if the table does not exist, and accepts retention periods under seven days.
- Soft and hard deletion look the same, because recovery is not emulated.
- Domains do not exist as objects.
- Git repositories are built in. Nothing outside textile is ever contacted, so credentials and connection IDs are accepted as given.
- Every new branch starts with an empty commit, so that it always has a commit ID. Commit IDs are random, not hashes. Branches have a simple line of commits, without merges.
- Names of organizations, owners, projects and repositories ignore case; those of branches, folders and files do not.
- An update from Git takes effect completely or not at all. In Fabric, some items can already be updated when another one fails.
- Item IDs inside definitions, such as the notebook of a pipeline, are the same in Git as in the workspace. Fabric replaces some of them.
- A deployment takes effect completely or not at all. If a fault makes it fail, its first step is shown as failed and the others as not started.
- While a deployment runs, its pipeline cannot be changed, but the items can.
- Item IDs inside deployed definitions stay the same, except for the model of a report. Fabric also rebinds some others, such as the default lakehouse of a notebook.
- A renamed folder only takes the deployed items with it. In Fabric, the others in it follow too.
- Two items of the same type and name cannot exist, so folders are never needed to pair them.
- An operation's effect is visible at once, even while the operation still reports `Running`. If it is going to fail or get stuck, there is no effect at all.
- Jobs succeed unless a fault says otherwise. Of `executionData`, only the engine of a notebook, the options and parameters of a dataflow, and the settings of table maintenance are checked.
- Scheduled jobs are recorded, with their due time, when someone next looks at the item's jobs. They therefore use the definition the item has at that moment. The service's limits on the number of jobs are not applied.
- Notebook runs report only the engine and one ID as `computeDetails`.
- Whether a dataflow has been published is not tracked, so a refresh with `SkipApplyChanges` also succeeds.
- `Retry-After` is always 1 second, where Microsoft's job examples show 60.
- Only top-level pipeline activities are simulated. All waves of activities take equal time.
- Power BI `webUrl`, `embedUrl` and `modelUrl` point at textile, so that a fake ID never leads to the real service. Only `modelUrl` works.
- `partitions` in an uploaded `model.json` are accepted, although real imports are said to need them removed.
- Daily refresh limits are not applied.
- XMLA works for every workspace, although real Fabric requires a capacity.
- XMLA reports a fixed compatibility level (1567) and shows no tables.
- Operation results are read when requested, so they reflect later changes.

## Known limits

- A `.pbix` cannot be generated from a report folder, or unpacked into one. Its model cannot be read or removed either.
- Two items of the same type cannot share a name, although Power BI allows it. Requests that need this return `501`.
- Converting a semantic model returns `501` for structured data sources, invalid TMDL and properties textile does not know, and names the place. Nothing is left out silently, except what the service sets itself, such as `modifiedTime`, and passwords of data sources, which are hidden.
- Converting a notebook to `fabricGitSource` loses outputs, execution counts, attachments of code cells, and most cell metadata. Raw cells and unknown sections return `501`, because no example of how Fabric stores them was found.
- A code line that looks exactly like a section marker, such as `# CELL ********************`, splits its cell when the source is converted.
- Definition contents are checked for structure, not meaning, and are returned unchanged unless a notebook or semantic model is converted. Real Fabric may rewrite them.

## XMLA findings

textile implements the `http://` form, at `/xmla/<workspaceId>`. Both forms were first tried on Windows with a throwaway server and `Microsoft.AnalysisServices` 19.120.4. The automated tests use the same library.

| Data source | .NET Framework 4.7.2 build | .NET 10 |
|---|---|---|
| `http://localhost:<port>/xmla` | Works | Works |
| `powerbi://localhost/v1.0/myorg/<workspace>` | Works, with the certificate accepted in the client process | Reached the last step, then refused the untrusted certificate |

- `powerbi://` always uses HTTPS. One call ignores a custom port and goes to 443, so textile would have to listen there. `--https-port 443` allows that, but the calls themselves are not emulated.
- Over `http://`, the client sends no token, so textile cannot require one on that path. It also names only the model, not the workspace, so the workspace must be part of the URL.
- `powerbi://` exchanges the bearer token for another one, then sends that with the scheme `MwcToken`. `clusterResolve` is sent without a token.
- `powerbi://` responses end with a zero byte. `http://` responses must not.
- Over `http://`, the client refuses the whole connection if any model name contains one of ``. , ; ' ` : / \ * | ? " & % $ ! + = ( ) [ ] { } < >``. Nothing in the server's answer changes that. Over `powerbi://` the same name worked. textile leaves such models out of the list, and returns an error when one is asked for.
- Loading a model is one batch of `TMSCHEMA_*` requests. Every answer needs a schema with columns, including a `Version` column, even when it has no rows.
- Saving a member sends `Create` or `Delete` of `RoleMemberships`, keyed by the numeric IDs the server returned.
- On .NET, `Microsoft.AnalysisServices` 19.120.4 supports `http://` only on Windows with the .NET Desktop runtime. On Linux it stops with `NotSupportedException` before sending anything.
- Not tested: the `SqlServer` PowerShell module, .NET 10 over `powerbi://` with a trusted certificate, and models with tables.
