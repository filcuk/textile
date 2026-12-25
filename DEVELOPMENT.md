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

The tests that use Microsoft's XMLA client only run on Windows.

### API specifications

The API tests check responses against `specs/`. To emulate more calls or move to newer specifications, edit `specs/update.py`, then run:

```shell
python specs/update.py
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

AOT builds must run on the operating system they target. On Linux they need `clang`, or add `-p:CppCompilerAndLinker=gcc`.

Check a published build, or a running container, with Python 3.10 or later:

```shell
python tests/smoke.py artifacts/win-x64-aot/textile.exe
python tests/smoke.py --url http://127.0.0.1:5080
```

## CI

`.github/workflows/ci.yml` runs on pull requests and on `main`:

| Job | Does |
|---|---|
| `test` | API tests on Windows, Linux and macOS; format check |
| `compat` | `fabric-tools` tests, against the commit in the repository variable `FABRIC_TOOLS_REF`; skipped when unset |
| `binaries` | AOT build and smoke test for Windows, Linux and macOS on x64 and ARM64; uploads each build |
| `container` | Image build and smoke test |

Nothing is released automatically.
