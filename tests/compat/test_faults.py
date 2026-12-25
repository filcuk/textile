"""Check that fabric-tools reports the failures textile simulates."""

from __future__ import annotations

from collections.abc import Callable
from pathlib import Path

import httpx
import pytest
from fabric_tools.client import FabricApiError, FabricClient

DEV = "10000000-0000-4000-8000-000000000001"
NOTEBOOK = "20000000-0000-4000-8000-000000000001"
FAILED = {"outcome": "Failed", "errorCode": "Broken", "message": "It broke"}


@pytest.fixture
def fault(textile: str) -> Callable[..., None]:
    def add(path: str, **settings) -> None:
        httpx.post(f"{textile}/_textile/faults", json={"path": path, **settings}).raise_for_status()

    return add


@pytest.fixture
def model(tmp_path: Path) -> Path:
    folder = tmp_path / "Model.SemanticModel"
    (folder / "definition").mkdir(parents=True)
    (folder / "definition.pbism").write_text('{"version": "4.0"}', encoding="utf-8")
    (folder / "definition/model.tmdl").write_text("model Model\n", encoding="utf-8")
    return folder


def test_failed_deploy(model: Path, cli, fabric: FabricClient, fault) -> None:
    fault("/v1/**", **FAILED)
    deploy = ("semantic-model", "deploy", "-o", str(model), "-t", DEV, "-n", "Model", "-s")
    assert "It broke" in cli(*deploy, expect=2)
    assert fabric.list_items(DEV, type="SemanticModel") == []
    cli(*deploy)


def test_failed_run(cli, fault) -> None:
    fault("/v1/**/jobs/**", **FAILED)
    assert "It broke" in cli("notebook", "run", "-t", f"{DEV}:{NOTEBOOK}", "-s", expect=2)


def test_failed_refresh(model: Path, cli, fabric: FabricClient, fault) -> None:
    cli("semantic-model", "deploy", "-o", str(model), "-t", DEV, "-n", "Model", "-s")
    (item,) = fabric.list_items(DEV, type="SemanticModel")
    fault("/v1.0/myorg/groups/*/datasets/*/refreshes", **FAILED)
    assert "It broke" in cli("semantic-model", "refresh", "-t", f"{DEV}:{item['id']}", "-s", expect=2)


def test_failed_import(cli, tmp_path: Path, fault) -> None:
    source = tmp_path / "Orders.json"
    source.write_text('{"name": "Orders"}', encoding="utf-8")
    fault("/v1.0/myorg/groups/*/imports", **FAILED)
    assert "It broke" in cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s", expect=2)


def test_throttling_is_an_error(fabric: FabricClient, fault) -> None:
    fault("/v1/workspaces/*/items", status=429, retryAfter=5)
    with pytest.raises(FabricApiError, match="RequestBlocked"):
        fabric.list_items(DEV)


def test_stuck_run_keeps_polling(fabric: FabricClient, fault) -> None:
    fault("/v1/**/jobs/**", outcome="Stuck")
    job = fabric.run_on_demand_item_job(DEV, NOTEBOOK, "RunNotebook")
    with pytest.raises(AssertionError, match="keeps polling"):
        fabric.wait_for_item_job(job)
