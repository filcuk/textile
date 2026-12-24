# textile

A local, stateful emulator of the Microsoft Fabric and Power BI REST APIs, for developing and testing tools without a real tenant.

> **Status: early scaffold.** Only the server shell exists. No Fabric or Power BI endpoint is emulated yet.

The first target is every API call made by [fabric-tools](https://github.com/filcuk/fabric-tools). Any tool that speaks HTTP will be able to use textile, whatever language it is written in.

## Usage

textile currently runs from source and needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```shell
dotnet run --project src/Textile -- serve --port 5080
```

| API | Base URL |
|---|---|
| Fabric (planned) | `http://127.0.0.1:5080/v1` |
| Power BI (planned) | `http://127.0.0.1:5080/v1.0/myorg` |
| textile health | `http://127.0.0.1:5080/_textile/health` |

The server only listens on the local machine.

## Troubleshooting

- **`501` with `TextileNotEmulated`**: textile does not support that call yet.
- **Port already in use**: choose another with `--port`.

## Licence

[MIT](LICENSE). textile is not affiliated with or endorsed by Microsoft.
