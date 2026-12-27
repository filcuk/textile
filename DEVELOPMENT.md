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

These build the .NET `fabric-tools` and run that program against a live textile. They need Windows, [uv](https://docs.astral.sh/uv/) and a `fabric-tools` checkout beside this one. The build output goes to `artifacts/`, not into that checkout.

```shell
dotnet build
cd tests/compat
uv run pytest
```

The tests that use Microsoft's XMLA client only run on Windows.

### Checks against real Fabric

`tests/fabric/` asks real Fabric and textile the same questions. Answers of real Fabric are kept in `tests/fabric/recordings/`, and CI compares textile with them, so nobody else needs access. There are no recordings yet.

Compare a running textile with the recordings:

```shell
python tests/fabric/run.py textile --url http://127.0.0.1:5080
```

Record real answers, with Python 3.10 or later and the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli):

```shell
az login --allow-no-subscriptions
python tests/fabric/run.py fabric --capacity <id>
python tests/fabric/run.py textile --new
python tests/fabric/run.py accept
```

1. The second command asks before it starts, creates workspaces named `textile-check-...` and deletes them at the end. If it was interrupted, `run.py clean-up` deletes them. Without `--capacity`, it only makes the checks that need none. Use a tenant where you are allowed to do this.
2. The third shows how a running textile differs from the new answers.
3. Read the files in `artifacts/fabric-checks/` before accepting them. Tokens, IDs, names and times are removed, and unknown text is replaced by `<text>`, but error messages come from the service.

`--only <group>` limits a run to some groups, and `--slow` adds checks that create many items. Instead of the Azure CLI, the variables `FABRIC_TOKEN` and `POWERBI_TOKEN` can hold tokens.

To add a check, write a function in `tests/fabric/checks/` and list it in `CHECKS` there. Give `known` a reason where textile differs on purpose.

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

Builds that contain .NET also get a `licenses` folder with the licences of everything they include.

Container image:

```shell
docker build --tag textile .
docker run --rm --publish 127.0.0.1:5080:5080 textile
```

Check a published build, or a running container, with Python 3.10 or later:

```shell
python tests/smoke.py artifacts/win-x64-aot/textile.exe
python tests/smoke.py --url http://127.0.0.1:5080
```

## CI

`.github/workflows/ci.yml` runs on pull requests, on `main` and before every release:

| Job | Does |
|---|---|
| `test` | API tests on Windows, Linux and macOS; format check |
| `compat` | `fabric-tools` tests, against the commit in the repository variable `FABRIC_TOOLS_REF`; skipped when unset |
| `binaries` | AOT build and smoke test for Windows, Linux and macOS on x64 and ARM64; uploads each build |
| `container` | Image build, smoke test and comparison with recorded answers of real Fabric, on x64 and ARM64; uploads each image |

## Releasing

1. Set `Version` in `src/Textile/Textile.csproj` and commit it.
2. Merge it to `main`, tag `main` with `v` and the version, for example `v0.2.0`, and push the tag.

`.github/workflows/release.yml` then runs all of CI. If everything passes, it publishes what CI built: the archives and their checksums as a GitHub release, and the image as `ghcr.io/filcuk/textile`. A version with a hyphen, such as `0.2.0-beta`, becomes a prerelease and does not move the image's `latest` tag.
