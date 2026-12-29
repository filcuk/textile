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
python tests/fabric/run.py fabric --workspace <id> --dry-run
az login --allow-no-subscriptions
python tests/fabric/run.py fabric --workspace <id>
python tests/fabric/run.py textile --new
python tests/fabric/run.py accept
```

1. The dry run needs a running textile, which takes the place of Fabric. It prints every change and sends nothing to Fabric.
2. The real run says what it will do and asks before it starts. Begin with one group, using `--only <group>`.
3. `textile --new` shows how a running textile differs from the new answers.
4. Read the files in `artifacts/fabric-checks/` before accepting them. Tokens, IDs, names and times are removed, and unknown text is replaced by `<text>`, but error messages come from the service.

Start only one run at a time, because each cleans up everything that is still listed, also from other runs.

Which checks run depends on the options. The others are listed as skipped.

| Option | Adds |
|---|---|
| none | Checks that need no capacity. They create ordinary workspaces |
| `--workspace <id>` | Checks that create items, in an existing workspace on a capacity |
| `--workspace <id> --reserved` | Also checks that need a whole workspace. It must be empty and only there for the checks |
| `--capacity <id>` | All of these, in new workspaces on that capacity, and checks that only work there |
| `--slow` | Checks that create many items |
| `--jobs` | Checks that run jobs, one at a time. Each is cancelled after 15 minutes |

Instead of the Azure CLI, the variables `FABRIC_TOKEN`, `POWERBI_TOKEN` and `ONELAKE_TOKEN` can hold tokens.

#### What a run may touch

`guard.py` looks at every request before it is sent:

- Reading is allowed everywhere. Changes are only allowed to workspaces, items and deployment pipelines that the same run created, all named `textile-check-<random>`, with underscores for lakehouses.
- Files in OneLake may only change in items that the run created, and a renamed file must also come from one.
- An existing workspace only receives new items. Its settings, roles, capacity, Git connection and other items are never changed, and it is never assigned to a deployment pipeline.
- Deployment pipelines of the run only take workspaces of the run. A workspace that a deployment creates must have a name of the run, and is deleted at the end like the others.

At the end, or with `run.py clean-up` after an interruption, an object is deleted only if the run recorded its ID and it still has its name. Objects whose creation was never confirmed are reported, not deleted. The items of an existing workspace are also listed before and after, by type and name, and differences are reported, including those made by other people.

What remains:

- People with access to the workspace see the test items while the checks run.
- Jobs share the capacity with everybody else. On a small or overloaded one, other people's notebooks may be refused or slowed down for a while.
- Your account may still be allowed to change other items, so this relies on `guard.py`. An account that has access to nothing else is safer. So is an empty workspace, which a capacity administrator can create or assign. Otherwise use a development workspace, not a production one.

#### Adding a check

Write a function in `tests/fabric/checks/` and list it in `CHECKS` there, with what it needs. Give `known` a reason where textile differs on purpose. If the guard refuses a request, extend its rules only for objects that the run created, and add a test to `test_harness.py`.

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

Check a published build, or a running container, with Python 3.10 or later. The first also needs `openssl`, for its HTTPS check:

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
