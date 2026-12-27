"""Run and refresh items through the fabric-tools program."""

from __future__ import annotations

from pathlib import Path

import pytest

from conftest import Api, wait_until

DEV = "10000000-0000-4000-8000-000000000001"
NOTEBOOK = "20000000-0000-4000-8000-000000000001"
PIPELINE = "20000000-0000-4000-8000-000000000002"


def jobs(api: Api, item: str) -> list[tuple[str, str]]:
    return [(row["jobType"], row["status"]) for row in api.jobs(DEV, item)]


@pytest.fixture
def dataflow(tmp_path: Path) -> Path:
    folder = tmp_path / "Sample.Dataflow"
    folder.mkdir()
    (folder / "queryMetadata.json").write_text('{"formatVersion": "202502", "name": "Sample"}', encoding="utf-8")
    (folder / "mashup.pq").write_text("section Section1;\n", encoding="utf-8")
    return folder


@pytest.mark.parametrize(
    ("command", "item", "job_type"), [("notebook", NOTEBOOK, "RunNotebook"), ("pipeline", PIPELINE, "Pipeline")]
)
def test_run(command: str, item: str, job_type: str, cli, api: Api) -> None:
    assert "run completed" in cli(command, "run", "-t", f"{DEV}:{item}", "-s")
    assert jobs(api, item) == [(job_type, "Completed")]

    assert "run started" in cli(command, "run", "-t", f"{DEV}:{item}", "-s", "--no-wait")
    assert jobs(api, item)[1] == (job_type, "InProgress")


def test_dataflow_refresh(dataflow: Path, cli, api: Api) -> None:
    cli("dataflow", "deploy", "-o", str(dataflow), "-t", DEV, "-n", "Sample", "-s")
    (item,) = api.items(DEV, "Dataflow")
    target = f"{DEV}:{item['id']}"
    assert "refresh completed" in cli("dataflow", "refresh", "-t", target, "-s")

    cli("dataflow", "refresh", "-t", target, "-s", "--no-wait")
    assert "Deduped" in cli("dataflow", "refresh", "-t", target, "-s", expect=2)


def test_pipeline_progress(cli) -> None:
    assert "1/1 Load Sales" in cli("pipeline", "run", "-t", f"{DEV}:{PIPELINE}", "-s")


def test_cancelled_run_is_reported(start, finish, api: Api) -> None:
    process = start("notebook", "run", "-t", f"{DEV}:{NOTEBOOK}", "-s")
    wait_until(lambda: api.jobs(DEV, NOTEBOOK))
    (job,) = api.jobs(DEV, NOTEBOOK)
    api.request("POST", f"/v1/workspaces/{DEV}/items/{NOTEBOOK}/jobs/instances/{job['id']}/cancel")
    assert "cancelled" in finish(process, expect=2).lower()


def test_dataflow_publish(dataflow: Path, cli) -> None:
    cli("dataflow", "deploy", "-o", str(dataflow), "-t", DEV, "-n", "Sample", "-s", "--publish")
