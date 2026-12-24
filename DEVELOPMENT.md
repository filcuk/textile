# Development

## Requirements

- .NET 10 SDK (pinned in `global.json`)
- For Native AOT builds on Windows: Visual Studio Build Tools with the C++ workload

## Commands

```shell
dotnet run --project src/Textile -- serve   # run
dotnet test                                 # test
dotnet format --verify-no-changes           # check formatting
```

## Publishing

Self-contained single file:

```shell
dotnet publish src/Textile -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o artifacts/win-x64
```

Native AOT:

```shell
dotnet publish src/Textile -c Release -r win-x64 -p:PublishAot=true -o artifacts/win-x64-aot
```

If linking fails with `'vswhere.exe' is not recognized`, add `C:\Program Files (x86)\Microsoft Visual Studio\Installer` to `PATH` for that shell.

AOT builds must run on the operating system they target. CI and releases are not set up yet.
