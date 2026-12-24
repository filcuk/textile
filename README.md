# textile

A local, stateful emulator of the Microsoft Fabric and Power BI REST APIs, for developing and testing tools without a real tenant.

> **Status: early development.** Workspaces, items, definitions, jobs and semantic model role members work. Power BI endpoints are not emulated yet.

The first target is every API call made by [fabric-tools](https://github.com/filcuk/fabric-tools). Any tool that speaks HTTP will be able to use textile, whatever language it is written in.

## Usage

textile currently runs from source and needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```shell
dotnet run --project src/Textile -- serve --seed demo
```

| API | Base URL |
|---|---|
| Fabric | `http://127.0.0.1:5080/v1` |
| Power BI (planned) | `http://127.0.0.1:5080/v1.0/myorg` |
| XMLA (role members only) | `http://127.0.0.1:5080/xmla/<workspaceId>` |
| textile health | `http://127.0.0.1:5080/_textile/health` |

The server only listens on the local machine. State is kept in memory unless you pass `--data <file>`. Run `serve --help` for all options.

### Tokens

Any non-empty bearer token is accepted. If your client reads claims from the token, `textile token` prints a fake one. Never send a real token to textile.

### Test controls

These endpoints need no token:

| Endpoint | Effect |
|---|---|
| `POST /_textile/reset` | Delete everything and reset the clock |
| `POST /_textile/seed` | Add workspaces and items; returns their IDs. See [the demo seed](src/Textile/Seeds/demo.json) for the format |
| `GET /_textile/clock` | Read the emulated time |
| `POST /_textile/clock/advance` | Move time forward, for example `{"seconds": 60}` |

## What is emulated

| Area | Support |
|---|---|
| Workspaces | List (with paging and `roles`), get, create, update, delete |
| Items | List (with paging and `type`), get, create, update, delete |
| Definitions | Get and update for the kinds below, including `updateMetadata` |
| Long-running operations | Status and result |
| Jobs | Run notebooks, pipelines and dataflows; dataflow apply changes and publish; list, get, cancel |
| Pipeline activity runs | Query by time, ordered by start |
| XMLA | List the roles of a semantic model; list, add and remove their members |
| Typed item URLs | Notebooks, data pipelines, dataflows, environments, org apps, reports, semantic models, user data functions, variable libraries |

Known limits:

- Definitions are returned in the format they were stored in. Asking for another format returns `501`. Notebooks default to `fabricGitSource` and semantic models to `TMDL`, so request `ipynb` or `TMSL` explicitly if that is what you stored.
- Notebooks and other items created without a definition have none to return.
- Reports must reference a semantic model that exists in textile.
- Job `parameters`, job schedules and the notebook-specific `notebooks/.../jobs/execute` URLs return `501`.

### Long-running operations

Definition calls answer `202` and finish by the first poll. Use `--operation-seconds` to keep them running for longer in emulated time, or `--synchronous` to get direct answers.

### Jobs

Nothing really runs: jobs simply succeed once their time is up, by the first poll unless you set `--job-seconds`. During that time, a pipeline works through its top-level activities in dependency order. Activities inside loops and conditions are not reported.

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

This path needs no token, because the client sends none over plain HTTP.

## Troubleshooting

- **`501` with `TextileNotEmulated`**: textile does not support that call or option yet.
- **`401`**: send any non-empty bearer token.
- **Port already in use**: choose another with `--port`.

## Licence

[MIT](LICENSE). textile is not affiliated with or endorsed by Microsoft.
