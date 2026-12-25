"""Starts textile once and points today's fabric-tools clients at it."""

from __future__ import annotations

import queue
import re
import subprocess
import threading
from collections.abc import Callable, Iterator
from pathlib import Path

import httpx
import pytest
from fabric_tools.cli import app
from fabric_tools.client import FabricClient
from fabric_tools.powerbi_client import PowerBiClient
from typer.testing import CliRunner

TEXTILE = Path(__file__).parents[2] / "src/Textile/bin/Debug/net10.0/textile.dll"
STARTUP_SECONDS = 30
MAX_WAITS = 50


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
def textile(server: str) -> Iterator[str]:
    """The server URL, with state reset and the demo workspaces loaded. Unsupported calls fail the test."""
    httpx.post(f"{server}/_textile/reset").raise_for_status()
    seed = Path(__file__).parents[2] / "src/Textile/Seeds/demo.json"
    httpx.post(f"{server}/_textile/seed", content=seed.read_bytes()).raise_for_status()
    yield server
    requests = httpx.get(f"{server}/_textile/requests").json()["value"]
    assert [entry for entry in requests if entry.get("errorCode") == "TextileNotEmulated"] == []


@pytest.fixture
def sleep(textile: str) -> Iterator[Callable[[float], None]]:
    """Moves textile's clock instead of waiting, and stops clients that would poll forever."""
    waits = 0

    def advance(seconds: float) -> None:
        nonlocal waits
        waits += 1
        assert waits <= MAX_WAITS, "the client keeps polling"
        control.post("/_textile/clock/advance", json={"seconds": seconds}).raise_for_status()

    with httpx.Client(base_url=textile) as control:
        yield advance


@pytest.fixture
def fabric(textile: str, sleep) -> Iterator[FabricClient]:
    with FabricClient(
        get_token=lambda: "fake", base_url=f"{textile}/v1", sleep=sleep
    ) as client:
        yield client


@pytest.fixture
def cli(textile: str, sleep, monkeypatch: pytest.MonkeyPatch, tmp_path: Path):
    """Runs the real fabric-tools CLI with every client it builds aimed at textile."""
    for client, base in ((FabricClient, "/v1"), (PowerBiClient, "/v1.0/myorg")):
        original = client.__init__
        defaults = {"get_token": lambda: "fake", "base_url": textile + base, "sleep": sleep}

        def init(self, _original=original, _defaults=defaults, **kwargs) -> None:
            _original(self, **{**_defaults, **kwargs})

        monkeypatch.setattr(client, "__init__", init)
    for name in ("AZURE_TENANT_ID", "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "FABRIC_TOOLS_READONLY"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("FABRIC_TOOLS_DISABLE_UPDATE_CHECK", "1")
    monkeypatch.chdir(tmp_path)

    def run(*args: str, expect: int = 0) -> str:
        result = CliRunner().invoke(app, list(args))
        assert result.exit_code == expect, f"{args}: exit {result.exit_code}\n{result.output}\n{result.exception!r}"
        return result.output

    return run
