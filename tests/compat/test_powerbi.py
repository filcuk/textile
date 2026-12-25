"""Use the Power BI features of fabric-tools through its CLI."""

from __future__ import annotations

import json
import zipfile
from collections.abc import Iterator
from pathlib import Path

import pytest
from fabric_tools.client import FabricClient
from fabric_tools.powerbi_client import PowerBiApiError, PowerBiClient

DEV = "10000000-0000-4000-8000-000000000001"
TEST = "10000000-0000-4000-8000-000000000002"
RDL = '<Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition">\n</Report>\n'


@pytest.fixture
def powerbi(textile: str, sleep) -> Iterator[PowerBiClient]:
    with PowerBiClient(get_token=lambda: "fake", base_url=f"{textile}/v1.0/myorg", sleep=sleep) as client:
        yield client


@pytest.fixture
def model(cli, fabric: FabricClient, tmp_path: Path) -> str:
    folder = tmp_path / "Model.SemanticModel"
    (folder / "definition").mkdir(parents=True)
    (folder / "definition.pbism").write_text('{"version": "4.0"}', encoding="utf-8")
    (folder / "definition/model.tmdl").write_text("model Model\n", encoding="utf-8")
    cli("semantic-model", "deploy", "-o", str(folder), "-t", DEV, "-n", "Model", "-s")
    (item,) = fabric.list_items(DEV, type="SemanticModel")
    return item["id"]


def pbix(path: Path, entry: str, content: str) -> Path:
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr(entry, content)
    return path


def test_dataflow_gen1(cli, powerbi: PowerBiClient, tmp_path: Path) -> None:
    source = tmp_path / "Orders.json"
    source.write_text(json.dumps({"name": "Orders", "version": "1.0", "entities": []}), encoding="utf-8")
    cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = powerbi.list_dataflows(DEV)
    remote = f"{DEV}:{row['objectId']}"

    copy = tmp_path / "copy.json"
    cli("dataflow-gen1", "download", "-o", remote, "-t", str(copy), "-s")
    assert json.loads(copy.read_text(encoding="utf-8")) == json.loads(source.read_text(encoding="utf-8"))
    cli("dataflow-gen1", "compare", "-o", str(copy), "-t", remote)
    assert "already exists" in cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s", expect=2)

    cli("dataflow-gen1", "deploy", "-o", remote, "-t", TEST, "-n", "Copied", "-s")
    assert [row["name"] for row in powerbi.list_dataflows(TEST)] == ["Copied"]
    cli("dataflow-gen1", "delete", "-t", remote, "-s")
    assert powerbi.list_dataflows(DEV) == []


@pytest.mark.xfail(strict=True, reason="fabric-tools passes an empty name when copying from a remote origin")
def test_dataflow_gen1_copy_keeps_its_name(cli, powerbi: PowerBiClient) -> None:
    powerbi.create_dataflow_from_model(DEV, b'{"name": "Orders"}')
    (row,) = powerbi.list_dataflows(DEV)
    cli("dataflow-gen1", "deploy", "-o", f"{DEV}:{row['objectId']}", "-t", TEST, "-s")


def test_paginated_report(cli, powerbi: PowerBiClient, tmp_path: Path) -> None:
    source = tmp_path / "Invoice.rdl"
    source.write_text(RDL, encoding="utf-8")
    cli("paginated-report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = powerbi.list_reports(DEV)
    assert (row["name"], row["reportType"]) == ("Invoice", "PaginatedReport")
    remote = f"{DEV}:{row['id']}"
    cli("paginated-report", "compare", "-o", str(source), "-t", remote)

    source.write_text(RDL.replace(">\n<", ">\n<!-- changed -->\n<"), encoding="utf-8")
    cli("paginated-report", "compare", "-o", str(source), "-t", remote, expect=1)
    powerbi.import_paginated_report(DEV, source.read_bytes(), display_name="Invoice", name_conflict="Overwrite")
    copy = tmp_path / "copy.rdl"
    cli("paginated-report", "download", "-o", remote, "-t", str(copy), "-s")
    assert copy.read_bytes() == source.read_bytes()

    cli("paginated-report", "delete", "-t", remote, "-s")
    assert powerbi.list_reports(DEV) == []


@pytest.mark.xfail(strict=True, reason="fabric-tools derives a name from the file, then rejects it as --name")
def test_paginated_report_overwrite(cli, powerbi: PowerBiClient, tmp_path: Path) -> None:
    source = tmp_path / "Invoice.rdl"
    source.write_text(RDL, encoding="utf-8")
    cli("paginated-report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = powerbi.list_reports(DEV)
    cli("paginated-report", "deploy", "-o", str(source), "-t", f"{DEV}:{row['id']}", "-s")


def test_pbix_with_model(cli, powerbi: PowerBiClient, fabric: FabricClient, tmp_path: Path) -> None:
    source = pbix(tmp_path / "Sales.pbix", "DataModel", "one")
    cli("report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = powerbi.list_reports(DEV)
    remote = f"{DEV}:{row['id']}"
    assert [item["id"] for item in fabric.list_items(DEV, type="SemanticModel")] == [row["datasetId"]]

    pbix(source, "DataModel", "two")
    cli("report", "deploy", "-o", str(source), "-t", remote, "-s")
    copy = tmp_path / "copy.pbix"
    cli("report", "download", "-o", remote, "-t", str(copy), "-s")
    assert copy.read_bytes() == source.read_bytes()


def test_pbix_with_live_connection(model: str, cli, powerbi: PowerBiClient, tmp_path: Path) -> None:
    connections = json.dumps({"Connections": [{"PbiModelDatabaseName": model}]})
    source = pbix(tmp_path / "Thin.pbix", "Connections", connections)
    cli("report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = powerbi.reports_bound_to_dataset(DEV, model)
    copy = tmp_path / "copy.pbix"
    assert "LiveConnect only" in cli("report", "download", "-o", f"{DEV}:{row['id']}", "-t", str(copy), "-s")
    assert copy.read_bytes() == source.read_bytes()


def test_semantic_model_refresh(model: str, cli, powerbi: PowerBiClient) -> None:
    target = f"{DEV}:{model}"
    assert "refresh completed" in cli("semantic-model", "refresh", "-t", target, "-s")
    assert "refresh started" in cli("semantic-model", "refresh", "-t", target, "-s", "--no-wait")
    assert [row["status"] for row in powerbi.list_dataset_refreshes(DEV, model)] == ["Unknown", "Completed"]
    assert "already executing" in cli("semantic-model", "refresh", "-t", target, "-s", expect=2)


def test_personal_workspace_is_not_a_group(powerbi: PowerBiClient) -> None:
    with pytest.raises(PowerBiApiError, match="GroupNotAccessible"):
        powerbi.get_group("10000000-0000-4000-8000-000000000003")
