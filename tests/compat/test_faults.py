"""Check that fabric-tools reports the failures textile simulates."""

from __future__ import annotations

import time
from pathlib import Path

from conftest import Api, wait_until

DEV = "10000000-0000-4000-8000-000000000001"
NOTEBOOK = "20000000-0000-4000-8000-000000000001"
FAILED = {"outcome": "Failed", "errorCode": "Broken", "message": "It broke"}


def test_failed_deploy(cli, api: Api, tmp_path: Path) -> None:
    folder = tmp_path / "Model.SemanticModel"
    (folder / "definition").mkdir(parents=True)
    (folder / "definition.pbism").write_text('{"version": "4.0"}', encoding="utf-8")
    (folder / "definition/model.tmdl").write_text("model Model\n", encoding="utf-8")
    api.fault("/v1/**", **FAILED)
    deploy = ("semantic-model", "deploy", "-o", str(folder), "-t", DEV, "-n", "Model", "-s")
    assert "It broke" in cli(*deploy, expect=2)
    assert api.items(DEV, "SemanticModel") == []
    cli(*deploy)


def test_failed_run(cli, api: Api) -> None:
    api.fault("/v1/**/jobs/**", **FAILED)
    assert "It broke" in cli("notebook", "run", "-t", f"{DEV}:{NOTEBOOK}", "-s", expect=2)


def test_failed_refresh(model: str, cli, api: Api) -> None:
    api.fault("/v1.0/myorg/groups/*/datasets/*/refreshes", **FAILED)
    assert "It broke" in cli("semantic-model", "refresh", "-t", f"{DEV}:{model}", "-s", expect=2)


def test_failed_import(cli, api: Api, tmp_path: Path) -> None:
    source = tmp_path / "Orders.json"
    source.write_text('{"name": "Orders"}', encoding="utf-8")
    api.fault("/v1.0/myorg/groups/*/imports", **FAILED)
    assert "It broke" in cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s", expect=2)


def test_throttling_is_an_error(cli, api: Api) -> None:
    api.fault("/v1/workspaces/*/items", status=429, retryAfter=5)
    assert "RequestBlocked" in cli("inspect", "item", "list", "-t", DEV, expect=2)


def test_stuck_run_keeps_polling(start, api: Api) -> None:
    api.fault("/v1/**/jobs/**", outcome="Stuck")
    process = start("notebook", "run", "-t", f"{DEV}:{NOTEBOOK}", "-s")
    # A normal run takes three seconds, so more polls than that show it is stuck.
    wait_until(lambda: sum("/jobs/instances/" in entry["path"] for entry in api.log()) >= 5)
    assert process.poll() is None


def test_failed_role_change(model: str, cli, api: Api) -> None:
    target = ("-t", f"{DEV}:{model}")
    add = ("semantic-model", "role", "member", "add", *target, "--role", "Readers", "--member", "ada@example.com", "-s")
    api.fault("/xmla/*", **FAILED)
    assert "It broke" in cli(*add, expect=2)
    assert "ada@example.com" not in cli("semantic-model", "role", "list", *target)
    cli(*add)


def test_unavailable_xmla(model: str, cli, api: Api) -> None:
    api.fault("/xmla/*", status=503, times=100)
    assert "(503)" in cli("semantic-model", "role", "list", "-t", f"{DEV}:{model}", expect=2)


def test_dropped_connection(cli, api: Api) -> None:
    api.fault("/v1/workspaces/*/items", drop="Request", times=100)
    assert "sending the request" in cli("inspect", "item", "list", "-t", DEV, expect=2)


def test_lost_answer_leaves_the_item(cli, api: Api, tmp_path: Path) -> None:
    source = tmp_path / "Orders.json"
    source.write_text('{"name": "Orders"}', encoding="utf-8")
    api.fault("/v1.0/myorg/groups/*/imports", drop="Answer")
    assert "sending the request" in cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s", expect=2)
    wait_until(lambda: len(api.dataflows(DEV)) == 1)


def test_slow_answer_is_awaited(cli, api: Api) -> None:
    api.fault("/v1/workspaces/*/items", delaySeconds=2)
    started = time.monotonic()
    cli("inspect", "item", "list", "-t", DEV)
    assert time.monotonic() - started >= 2
