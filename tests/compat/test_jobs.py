"""Run and refresh items through the fabric-tools CLI."""

from __future__ import annotations

from pathlib import Path

import httpx
import pytest
from fabric_tools.client import FabricApiError, FabricClient
from fabric_tools.parsing import Target
from fabric_tools.pipeline.progress import pipeline_progress

DEV = "10000000-0000-4000-8000-000000000001"
NOTEBOOK = "20000000-0000-4000-8000-000000000001"
PIPELINE = "20000000-0000-4000-8000-000000000002"


def jobs(fabric: FabricClient, item: str) -> list[tuple[str, str]]:
    rows = fabric.request("GET", f"/workspaces/{DEV}/items/{item}/jobs/instances")["value"]
    return [(row["jobType"], row["status"]) for row in rows]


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
def test_run(command: str, item: str, job_type: str, cli, fabric: FabricClient) -> None:
    assert "run completed" in cli(command, "run", "-t", f"{DEV}:{item}", "-s")
    assert jobs(fabric, item) == [(job_type, "Completed")]

    assert "run started" in cli(command, "run", "-t", f"{DEV}:{item}", "-s", "--no-wait")
    assert jobs(fabric, item)[1] == (job_type, "InProgress")


def test_dataflow_refresh(dataflow: Path, cli, fabric: FabricClient) -> None:
    cli("dataflow", "deploy", "-o", str(dataflow), "-t", DEV, "-n", "Sample", "-s")
    (item,) = fabric.list_items(DEV, type="Dataflow")
    target = f"{DEV}:{item['id']}"
    assert "refresh completed" in cli("dataflow", "refresh", "-t", target, "-s")

    cli("dataflow", "refresh", "-t", target, "-s", "--no-wait")
    assert "Deduped" in cli("dataflow", "refresh", "-t", target, "-s", expect=2)


def test_pipeline_progress(fabric: FabricClient) -> None:
    job = fabric.run_on_demand_item_job(DEV, PIPELINE, "Pipeline")
    detail = pipeline_progress(fabric, Target(DEV, PIPELINE), job)
    seen: list[str | None] = []
    fabric.wait_for_item_job(job, on_poll=lambda payload: seen.append(detail(payload)))
    assert seen
    assert set(seen) == {"1/1 Load Sales"}


def test_cancelled_run_is_reported(textile: str, fabric: FabricClient) -> None:
    job = fabric.run_on_demand_item_job(DEV, NOTEBOOK, "RunNotebook")
    assert job.location
    httpx.post(f"{job.location}/cancel", headers={"Authorization": "Bearer fake"}).raise_for_status()
    with pytest.raises(FabricApiError, match="cancelled"):
        fabric.wait_for_item_job(job)


@pytest.mark.xfail(
    strict=True,
    reason="fabric-tools waits for 'Succeeded', but the published job instance status is 'Completed'",
)
def test_dataflow_publish(dataflow: Path, cli) -> None:
    cli("dataflow", "deploy", "-o", str(dataflow), "-t", DEV, "-n", "Sample", "-s", "--publish")
