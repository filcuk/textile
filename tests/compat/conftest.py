"""Starts textile once and points today's fabric-tools clients at it."""

from __future__ import annotations

import queue
import re
import subprocess
import threading
from collections.abc import Iterator
from pathlib import Path

import httpx
import pytest
from fabric_tools.client import FabricClient

TEXTILE = Path(__file__).parents[2] / "src/Textile/bin/Debug/net10.0/textile.dll"
STARTUP_SECONDS = 30


@pytest.fixture(scope="session")
def server() -> Iterator[str]:
    assert TEXTILE.is_file(), "Build textile first: dotnet build"
    process = subprocess.Popen(
        ["dotnet", str(TEXTILE), "serve", "--port", "0", "--page-size", "2"],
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
def textile(server: str) -> str:
    """The server URL, with state reset and the demo workspaces loaded."""
    httpx.post(f"{server}/_textile/reset").raise_for_status()
    seed = Path(__file__).parents[2] / "src/Textile/Seeds/demo.json"
    httpx.post(f"{server}/_textile/seed", content=seed.read_bytes()).raise_for_status()
    return server


@pytest.fixture
def fabric(textile: str) -> Iterator[FabricClient]:
    with FabricClient(
        get_token=lambda: "fake", base_url=f"{textile}/v1", sleep=lambda _: None
    ) as client:
        yield client
