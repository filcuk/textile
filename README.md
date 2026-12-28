# textile

A local, stateful emulator of the Microsoft Fabric and Power BI REST APIs, for developing and testing tools without a real tenant.

> **Status: early development.** Every API call that `fabric-tools` makes is emulated, and failures can be simulated. Behaviour follows Microsoft's specifications and documentation, but has not been compared with the real service yet. [DESIGN.md](DESIGN.md#fidelity) lists what is assumed.

The first target is every API call made by [fabric-tools](https://github.com/filcuk/fabric-tools). Any tool that speaks HTTP will be able to use textile, whatever language it is written in.

## Usage

Download the archive for your system from [Releases](https://github.com/filcuk/textile/releases), unpack it and run:

```shell
./textile serve --seed demo
```

Nothing else needs to be installed. The programs are not signed, so Windows and macOS may warn about them. On macOS, `xattr -d com.apple.quarantine textile libe_sqlite3.dylib` removes the block.

To run from source instead, use `dotnet run --project src/Textile -- serve --seed demo` with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

| API | Base URL |
|---|---|
| Fabric | `http://127.0.0.1:5080/v1` |
| Power BI | `http://127.0.0.1:5080/v1.0/myorg` |
| OneLake files | `http://127.0.0.1:5080/onelake` |
| XMLA (role members only) | `http://127.0.0.1:5080/xmla/<workspaceId>` |
| textile health | `http://127.0.0.1:5080/_textile/health` |

The server only listens on the local machine, unless you change it with `--listen`. State is kept in memory unless you pass `--data <file>`. Run `serve --help` for all options.

### Container

```shell
docker run --rm --publish 127.0.0.1:5080:5080 ghcr.io/filcuk/textile --seed demo
```

Options after the image name are passed to `serve`. Keep `127.0.0.1` in `--publish`, because textile has no real sign-in and accepts any token.

To keep the state, add `--volume textile:/home/app` before the image name and `--data /home/app/textile.db` after it.

### HTTPS

Some clients, such as Microsoft's Azure Storage libraries, refuse to send tokens over plain HTTP. Add HTTPS on a port of its own; plain HTTP stays available:

```shell
./textile serve --https-port 5443
```

This uses the development certificate of the .NET SDK. Create it once with `dotnet dev-certs https --trust`, which also makes your computer trust it.

Without the SDK, or in a container, pass your own certificate, for example from [mkcert](https://github.com/FiloSottile/mkcert):

```shell
./textile serve --https-port 5443 --certificate cert.pem --certificate-key key.pem
```

- PEM and PFX files work. If the key is in the same PEM file, leave out `--certificate-key`.
- textile reads the password of an encrypted file from the variable `TEXTILE_CERTIFICATE_PASSWORD`.
- The client must trust the certificate, and it must contain the name or address that the client uses. Some tools ignore the trust settings of the system: Python's `requests` reads `REQUESTS_CA_BUNDLE`, and Node.js reads `NODE_EXTRA_CA_CERTS`.
- For a container, also publish the port and mount the files, which its user must be able to read.

### Tokens

Any non-empty bearer token is accepted. If your client reads claims from the token, `textile token` prints a fake one. Never send a real token to textile.

### Test controls

These endpoints need no token:

| Endpoint | Effect |
|---|---|
| `POST /_textile/reset` | Delete everything and reset the clock |
| `POST /_textile/seed` | Add capacities, workspaces and items; returns their IDs. See [the demo seed](src/Textile/Seeds/demo.json) for the format |
| `GET /_textile/clock` | Read the emulated time |
| `POST /_textile/clock/advance` | Move time forward, for example `{"seconds": 60}` |
| `POST /_textile/faults` | Make matching requests fail or answer slowly; see below |
| `GET /_textile/faults` | List faults, with how often each one still applies |
| `DELETE /_textile/faults`, `DELETE /_textile/faults/{id}` | Remove all faults, or one |
| `GET /_textile/git/...`, `POST /_textile/git/...` | Fill and read Git repositories; see [below](#git-repositories) |
| `GET /_textile/requests` | List the latest 1000 API requests, oldest first |
| `DELETE /_textile/requests` | Empty that list |

### Folders in seeds

An item in a seed can name its `folder`, such as `"folder": "Sales/Raw"`. Missing folders are created.

### Git repositories

Workspaces connect to repositories inside textile, never to real ones. `git clone`, `git push` and pull requests do not work with them. Use these calls instead, which name a repository like Fabric's own `connect`:

```json
POST /_textile/git/branches
{"gitProviderDetails": {"gitProviderType": "GitHub", "ownerName": "me", "repositoryName": "demo", "branchName": "main"}}

POST /_textile/git/commits
{"gitProviderDetails": {...}, "message": "Edit", "files": [{"path": "Load.Notebook/notebook-content.py", "content": "print(1)"}]}
```

| Call | Effect |
|---|---|
| `GET /_textile/git/branches` | List all branches with their latest commit |
| `POST /_textile/git/branches` | Add an empty branch, and the repository if it is new. `from` starts it at another branch or commit |
| `GET /_textile/git/commits?<names>` | List the commits of a branch, latest first |
| `POST /_textile/git/commits` | Commit files. Each has a `path`, and one of `content`, `contentBase64` or `"deleted": true`, which also deletes folders |
| `GET /_textile/git/files?<names>` | Read all files of a branch, or of an older `commit` |

`<names>` are the fields of `gitProviderDetails`, such as `gitProviderType=GitHub&ownerName=me&repositoryName=demo&branchName=main`. With a `directoryName`, paths are relative to it.

### Capacities

One active capacity always exists: `c0000000-0000-4000-8000-000000000001`. A seed can add more. Only `displayName` is required:

```json
{"capacities": [{"id": "c0000000-0000-4000-8000-000000000002", "displayName": "Paused", "sku": "F2", "region": "North Europe", "state": "Inactive"}]}
```

A workspace cannot use a capacity that textile does not know.

### Simulated failures

Answer the next two item listings with an error:

```json
{"method": "GET", "path": "/v1/workspaces/*/items", "times": 2, "status": 429, "retryAfter": 5}
```

Let the next job start normally and then fail:

```json
{"path": "/v1/**/jobs/**", "outcome": "Failed", "errorCode": "MyError", "message": "It broke"}
```

Do the next import, but lose the connection before its answer arrives:

```json
{"path": "/v1.0/myorg/groups/*/imports", "drop": "Answer"}
```

| Field | Meaning |
|---|---|
| `path` | Starts with `/v1/`, `/v1.0/`, `/onelake/` or `/xmla/`. `*` matches within one segment, `**` across several |
| `method` | Optional; any method by default |
| `times` | How many requests it applies to; 1 by default |
| `status` | Answer with this error (400 to 599) and do nothing else. `retryAfter` adds the header, in seconds |
| `drop` | Close the connection without an answer: `Request` does nothing else, `Answer` handles the request first |
| `delaySeconds` | Wait this long in real time before handling the request, up to 600. The emulated clock has no effect on it |
| `outcome` | `Failed` or `Stuck`, for the operation, job, import or refresh that the request starts |
| `errorCode`, `message` | Optional error details, for `status` and `Failed` |

Give one of `status`, `drop` or `outcome`. `delaySeconds` can stand alone or go with `status` or `drop`. If the client gives up during the delay, the request is not handled. An `outcome` waits for a request that really starts such work, so it is not used up by others. Match the request that starts the work, not the one that polls it.

Failed or stuck operations and imports change nothing. Stuck work never finishes, but a stuck job can be cancelled.

For XMLA, `Failed` refuses the next change of role members and passes `message` to the client, while `Stuck` is not available. Microsoft's client library reports a `status` only by its number, without `errorCode` and `message`.

### Request log

Each entry has the method, path, query, status, error code, and the fault that applied. The status is missing if the connection was dropped. Headers and bodies are never recorded, and query values that look like secrets are hidden. Look for `TextileNotEmulated` to find calls that textile does not support.

## What is emulated

[COVERAGE.md](COVERAGE.md) lists every address.

| Area | Support |
|---|---|
| Workspaces | List (with paging and `roles`), get, create, update, delete |
| Workspace roles | List, get, add, change, delete. Stored, but not enforced |
| Capacities | List, get; assign a workspace to one, or unassign it |
| Items | List (with paging, `type`, `rootFolderId` and `recursive`), get, create, update, move, delete |
| Lakehouses | Create with or without schemas, read properties, list tables, table maintenance as a simulated job; each has a SQL endpoint |
| OneLake files | List, create, write, read, rename and delete files and folders in lakehouses |
| Folders | List, get, create, rename, move, delete |
| Git integration | Connect to a [built-in repository](#git-repositories), credentials, initialize, status, commit all or selected items, update from Git |
| Deployment pipelines | Create, update and delete pipelines, stages and admins; assign workspaces; list stage items; deploy all or selected items; history |
| Definitions | Get and update for the kinds below, including `updateMetadata` |
| Long-running operations | Status and result |
| Jobs | Run notebooks, pipelines, dataflows and table maintenance; dataflow apply changes and publish; list, get, cancel |
| Job schedules | Create, list, get, update, delete; scheduled jobs start as the clock advances |
| Pipeline activity runs | Query by time, ordered by start |
| Power BI workspaces | List (with common filters), get, create, rename, delete |
| Power BI datasets | List, get, delete |
| Power BI reports | List, get, delete, export; includes paginated reports |
| Power BI imports | Upload `.pbix`, `.xlsx`, `.rdl` and Gen1 dataflow `model.json` files; list, get status |
| Gen1 dataflows | List, get `model.json`, delete |
| Semantic model refresh | Standard and enhanced; start, history, details, cancel |
| XMLA | List the roles of a semantic model; list, add and remove their members |
| Typed item URLs | Notebooks, data pipelines, dataflows, environments, lakehouses, org apps, reports, semantic models, user data functions, variable libraries |

Known limits:

- Definitions are returned in the format they were stored in. Only notebooks and semantic models are converted. Notebooks default to `fabricGitSource`, which has no outputs, and are also available as `ipynb`. Semantic models default to `TMDL` and are also available as `TMSL`; a few rare properties return `501`. Other kinds return `501` for another format.
- Items created without a definition return a default one, as a new item would have. Its exact contents are a best guess.
- Reports must reference a semantic model that exists in textile.
- Job parameters and `executionData` are checked but have no effect, because nothing really runs. Notebook runs report no exit value or monitoring links.
- If a clock jump makes many scheduled jobs due at once, only the last 100 of each schedule appear. Simulated failures do not apply to scheduled jobs.

### Lakehouses

- The SQL endpoint is an item of its own, but only changes together with its lakehouse. Its `connectionString` leads nowhere, so nothing can connect to it.
- Shortcuts and access roles in a definition are stored but have no effect.
- Table maintenance checks its settings, but not whether the table exists.
- A folder in `Tables` that has a `_delta_log` is listed as a table. Its `location` leads nowhere. As in Fabric, tables of lakehouses with schemas cannot be listed this way.
- Loading tables, Livy sessions and materialized views return `501`.

### OneLake files

`/onelake` takes the place of `https://onelake.dfs.fabric.microsoft.com`. Name the workspace and the item, or use the ID of each:

```
/onelake/My workspace/My_lakehouse.Lakehouse/Files/sales.csv
/onelake/<workspaceId>/<lakehouseId>/Files/sales.csv
```

Microsoft's Azure Storage libraries for Data Lake work with it. They need [HTTPS](#https), for example in Python:

```python
service = DataLakeServiceClient("https://127.0.0.1:5443/onelake", credential=credential)
files = service.get_file_system_client("My workspace").get_directory_client("My_lakehouse.Lakehouse/Files")
```

- The credential can return any token, such as the one that `textile token` prints.
- Only lakehouses have files. Those of other items return `501`.
- The Blob API is limited to what these libraries need for reading. Its other calls return `501`, as do leases, and tools that only use it, such as `deltalake`, do not work.
- Access rights cannot be changed, as in OneLake, and are not enforced.
- A single request can carry up to 192 MB. Contents are kept in memory, or in the `--data` file.

### Git integration

- The branch must exist before a workspace can connect to it. The workspace also needs a capacity.
- Sign-in to Azure DevOps or GitHub is not checked, and any connection ID is accepted.
- A workspace or repository with items that Fabric supports in Git but textile does not, such as warehouses, returns `501`.
- An update applies completely or not at all, while Fabric can stop halfway. Updated items keep their IDs; new ones get new IDs.
- Updates that change or delete workspace items need `options.allowOverrideItems`, and conflicts need `conflictResolution`.
- Committing single files, deployment plans and options for single items return `501`.
- Reports refer to models of the same workspace by path. Other IDs inside definitions, such as the notebook of a pipeline, are not replaced as Fabric does.

### Deployment pipelines

- Assigned workspaces need a capacity, and cannot be deleted until they are unassigned.
- Items are paired by deploying, or by type and name when a workspace is assigned. A deployment overwrites paired items, creates the others, and fails if the name of a new one is taken.
- A deployed report uses the model of its new stage, which must be there or be deployed with it. Other IDs inside definitions, such as the notebook of a pipeline, are not replaced as Fabric does.
- Only definitions, names, descriptions and folders are copied. Files of lakehouses, members of model roles and schedules stay in their stage.
- A deployment applies completely or not at all, while Fabric can stop halfway.
- Deployment plans, options for single items, and deploying items that were imported from a file or that textile does not support, such as warehouses, return `501`. Deployment rules do not exist, as they are only in the Fabric portal.

### Power BI

Both APIs share one set of data: a report deployed through Fabric also appears in the Power BI list, with its `datasetId`.

- A `.pbix` is stored and exported as is. textile only checks whether it contains a semantic model or connects to one, which must exist in textile.
- Exporting a `.pbix` returns `501` when textile would have to build one: for a report deployed from a folder, after its model was changed separately, or with `LiveConnect` for a file that contains its model.
- The definition of a report or model that came from a `.pbix` is not available, and its roles are not shown over XMLA.
- Gen1 dataflows appear only in the Power BI API, and Gen2 dataflows only in the Fabric API.
- My workspace is not a group. Use the addresses without `groups/{id}`, such as `/reports`. If there is no such workspace, textile creates it when first used.
- An `.xlsx` creates an empty model and a report, neither of which can be exported. Workbooks on OneDrive are not supported.
- Enhanced refresh needs a workspace with a `capacityId`. Its options are checked, but tables are not looked up and `timeout` has no effect.

Imports take as long as `--operation-seconds`, and refreshes as long as `--job-seconds`.

### Long-running operations

Definition calls answer `202` and finish by the first poll. Use `--operation-seconds` to keep them running for longer in emulated time, or `--synchronous` to get direct answers.

### Jobs

Nothing really runs: jobs succeed once their time is up, by the first poll unless you set `--job-seconds`. During that time, a pipeline works through its top-level activities in dependency order. Activities inside loops and conditions are not reported.

A dataflow job is skipped (`Deduped`) while another of the same type is in progress.

A finished job reports `Completed`, never `Succeeded`, and that includes `applyChanges`.

### Semantic model roles

Microsoft's client library (`Microsoft.AnalysisServices`) can manage role members with this connection string:

```
Data Source=http://127.0.0.1:5080/xmla/<workspaceId>;Initial Catalog=<model name>
```

Roles come from the deployed model definition. Only their members can be changed this way. Tables and measures are not shown, so the model looks empty apart from its roles. Queries, scripts and other changes fail with an error. `powerbi://` addresses are not supported.

Members are kept apart from the definition: downloading the model does not include members added over XMLA, and deploying it again keeps the members of roles that still exist.

Microsoft's client refuses model names with punctuation such as `.`, `&` or brackets over plain HTTP. textile hides those models from the list, and explains the problem if you connect to one.

Over plain HTTP, that client only works on Windows. textile itself serves this path on every system.

This path needs no token, because the client sends none over plain HTTP.

## Troubleshooting

- **`501` with `TextileNotEmulated`**: textile does not support that call or option yet.
- **`401`**: send any non-empty bearer token.
- **Port already in use**: choose another with `--port`.

## Licence

[MIT](LICENSE). textile is not affiliated with or endorsed by Microsoft.
