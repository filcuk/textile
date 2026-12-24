# textile

A local, stateful emulator of the Microsoft Fabric and Power BI REST APIs, for developing and testing tools without a real tenant.

> **Status: early development.** Workspaces and basic item management work. Definitions, jobs and Power BI endpoints are not emulated yet.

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
| Items | List (with paging and `type`), get, create without a definition, update, delete |
| Typed item URLs | Notebooks, data pipelines, dataflows, environments, org apps, reports, semantic models, user data functions, variable libraries |

Reports and semantic models cannot be created through the API yet, because they need a definition. They can be seeded.

## Troubleshooting

- **`501` with `TextileNotEmulated`**: textile does not support that call or option yet.
- **`401`**: send any non-empty bearer token.
- **Port already in use**: choose another with `--port`.

## Licence

[MIT](LICENSE). textile is not affiliated with or endorsed by Microsoft.
