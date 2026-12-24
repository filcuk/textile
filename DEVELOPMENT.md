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

### Compatibility tests

These run today's Python `fabric-tools` clients against a live textile. They need [uv](https://docs.astral.sh/uv/) and a `fabric-tools` checkout beside this one.

```shell
dotnet build
cd tests/compat
uv run pytest
```

After changing `fabric-tools`, run `uv sync --reinstall-package fabric-tools` first.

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
