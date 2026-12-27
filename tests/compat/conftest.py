"""Builds fabric-tools, starts textile, and runs the real program against it."""

from __future__ import annotations

import os
import queue
import re
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Iterator
from pathlib import Path

import httpx
import pytest

ROOT = Path(__file__).parents[2]
TEXTILE = ROOT / "src/Textile/bin/Debug/net10.0/textile.dll"
SOURCE = ROOT.parent / "fabric-tools/dotnet/src/FabricTools.Cli"
ARTIFACTS = ROOT / "artifacts/fabric-tools"
PROGRAM = ARTIFACTS / "bin/FabricTools.Cli/debug/fabric-tools.exe"
STARTUP_SECONDS = 30
COMMAND_SECONDS = 60
DEV = "10000000-0000-4000-8000-000000000001"


def pytest_configure(config: pytest.Config) -> None:
    """Build once, before the parallel workers start. The output stays outside the fabric-tools checkout."""
    if hasattr(config, "workerinput"):
        return
    if sys.platform != "win32":
        pytest.exit("fabric-tools only runs on Windows", returncode=1)
    if not SOURCE.is_dir():
        pytest.exit(f"No .NET fabric-tools checkout at {SOURCE}", returncode=1)
    build = subprocess.run(
        ["dotnet", "build", str(SOURCE), "--artifacts-path", str(ARTIFACTS), "-v", "q", "-nologo"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if build.returncode != 0:
        pytest.exit(f"fabric-tools did not build:\n{build.stdout}{build.stderr}", returncode=1)


class Api:
    """Looks at textile directly, to check what fabric-tools did."""

    def __init__(self, http: httpx.Client) -> None:
        self.http = http

    def request(self, method: str, path: str, **kwargs) -> dict:
        response = self.http.request(method, path, **kwargs)
        response.raise_for_status()
        return response.json() if response.content else {}

    def get(self, path: str) -> dict:
        return self.request("GET", path)

    def items(self, workspace: str, kind: str) -> list[dict]:
        rows: list[dict] = []
        url: str | None = f"/v1/workspaces/{workspace}/items?type={kind}"
        while url:
            page = self.get(url)
            rows += page["value"]
            url = page.get("continuationUri")
        return rows

    def reports(self, workspace: str) -> list[dict]:
        return self.get(f"/v1.0/myorg/groups/{workspace}/reports")["value"]

    def dataflows(self, workspace: str) -> list[dict]:
        return self.get(f"/v1.0/myorg/groups/{workspace}/dataflows")["value"]

    def jobs(self, workspace: str, item: str) -> list[dict]:
        return self.get(f"/v1/workspaces/{workspace}/items/{item}/jobs/instances")["value"]

    def log(self) -> list[dict]:
        return self.get("/_textile/requests")["value"]

    def fault(self, path: str, **settings) -> None:
        self.request("POST", "/_textile/faults", json={"path": path, **settings})


def wait_until(condition: Callable[[], object], seconds: float = 20) -> None:
    deadline = time.monotonic() + seconds
    while not condition():
        assert time.monotonic() < deadline, "timed out"
        time.sleep(0.05)


@pytest.fixture(scope="session")
def server() -> Iterator[str]:
    assert TEXTILE.is_file(), "Build textile first: dotnet build"
    process = subprocess.Popen(
        ["dotnet", str(TEXTILE), "serve", "--port", "0", "--page-size", "2", "--job-seconds", "3"],
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
    )
    found: queue.Queue[str | None] = queue.Queue()
    log: list[str] = []

    def drain() -> None:
        assert process.stdout is not None
        for line in process.stdout:
            log.append(line)
            if match := re.search(r"listening on: (http://\S+)", line):
                found.put(match[1])
        found.put(None)

    threading.Thread(target=drain, daemon=True).start()
    try:
        url = found.get(timeout=STARTUP_SECONDS)
        assert url, "textile did not start:\n" + "".join(log)
        yield url
    finally:
        process.terminate()
        process.wait(timeout=10)


@pytest.fixture
def api(server: str) -> Iterator[Api]:
    """State is reset and the demo workspaces are loaded. Unsupported calls fail the test."""
    with httpx.Client(base_url=server, headers={"Authorization": "Bearer fake"}) as http:
        api = Api(http)
        api.request("POST", "/_textile/reset")
        api.request("POST", "/_textile/seed", content=(ROOT / "src/Textile/Seeds/demo.json").read_bytes())
        yield api
        assert [entry for entry in api.log() if entry.get("errorCode") == "TextileNotEmulated"] == []


@pytest.fixture
def start(api: Api, server: str, tmp_path: Path) -> Iterator[Callable[..., subprocess.Popen]]:
    """Starts fabric-tools without waiting. Its settings, cache and working folder are the test's own."""
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith(("FABRIC_TOOLS_", "AZURE_"))}
    env |= {
        "FABRIC_TOOLS_ENDPOINT": server,
        "FABRIC_TOOLS_DISABLE_UPDATE_CHECK": "1",
        "FABRIC_TOOLS_GUID_LENGTH": "full",
        "LOCALAPPDATA": str(tmp_path / "appdata"),
    }
    started: list[subprocess.Popen] = []

    def run(*args: str) -> subprocess.Popen:
        process = subprocess.Popen(
            [str(PROGRAM), *args],
            cwd=tmp_path,
            env=env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        started.append(process)
        return process

    yield run
    for process in started:
        if process.poll() is None:
            process.kill()
        process.communicate()


@pytest.fixture
def finish() -> Callable[..., str]:
    """Waits for a started program, checks its exit code and returns its output without boxes and line breaks."""

    def wait(process: subprocess.Popen, expect: int = 0) -> str:
        output, _ = process.communicate(timeout=COMMAND_SECONDS)
        assert process.returncode == expect, f"{process.args}: exit {process.returncode}\n{output}"
        return " ".join(output.replace("│", " ").split())

    return wait


@pytest.fixture
def cli(start, finish) -> Callable[..., str]:
    def run(*args: str, expect: int = 0) -> str:
        return finish(start(*args), expect)

    return run


@pytest.fixture
def model(cli, api: Api, tmp_path: Path) -> str:
    """The ID of a deployed semantic model with a role."""
    folder = tmp_path / "Model.SemanticModel"
    (folder / "definition/roles").mkdir(parents=True)
    (folder / "definition.pbism").write_text('{"version": "4.0"}', encoding="utf-8")
    (folder / "definition/model.tmdl").write_text("model Model\n\nref role Readers\n", encoding="utf-8")
    (folder / "definition/roles/Readers.tmdl").write_text("role Readers\n\tmodelPermission: read\n", encoding="utf-8")
    cli("semantic-model", "deploy", "-o", str(folder), "-t", DEV, "-n", "Model", "-s")
    (item,) = api.items(DEV, "SemanticModel")
    return item["id"]
