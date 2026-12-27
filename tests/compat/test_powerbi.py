"""Use the Power BI features of fabric-tools through its program."""

from __future__ import annotations

import json
import zipfile
from pathlib import Path

from conftest import Api

DEV = "10000000-0000-4000-8000-000000000001"
TEST = "10000000-0000-4000-8000-000000000002"
MINE = "10000000-0000-4000-8000-000000000003"
RDL = '<Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition">\n</Report>\n'


def pbix(path: Path, entry: str, content: str) -> Path:
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr(entry, content)
    return path


def test_dataflow_gen1(cli, api: Api, tmp_path: Path) -> None:
    source = tmp_path / "Orders.json"
    source.write_text(json.dumps({"name": "Orders", "version": "1.0", "entities": []}), encoding="utf-8")
    cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = api.dataflows(DEV)
    remote = f"{DEV}:{row['objectId']}"

    copy = tmp_path / "copy.json"
    cli("dataflow-gen1", "download", "-o", remote, "-t", str(copy), "-s")
    assert json.loads(copy.read_text(encoding="utf-8")) == json.loads(source.read_text(encoding="utf-8"))
    cli("dataflow-gen1", "compare", "-o", str(copy), "-t", remote)
    assert "already exists" in cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s", expect=2)

    cli("dataflow-gen1", "deploy", "-o", remote, "-t", TEST, "-n", "Copied", "-s")
    assert [row["name"] for row in api.dataflows(TEST)] == ["Copied"]
    cli("dataflow-gen1", "delete", "-t", remote, "-s")
    assert api.dataflows(DEV) == []


def test_dataflow_gen1_copy_keeps_its_name(cli, api: Api, tmp_path: Path) -> None:
    source = tmp_path / "Orders.json"
    source.write_text('{"name": "Orders"}', encoding="utf-8")
    cli("dataflow-gen1", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = api.dataflows(DEV)
    cli("dataflow-gen1", "deploy", "-o", f"{DEV}:{row['objectId']}", "-t", TEST, "-s")
    assert [row["name"] for row in api.dataflows(TEST)] == ["Orders"]


def test_paginated_report(cli, api: Api, tmp_path: Path) -> None:
    source = tmp_path / "Invoice.rdl"
    source.write_text(RDL, encoding="utf-8")
    cli("paginated-report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = api.reports(DEV)
    assert (row["name"], row["reportType"]) == ("Invoice", "PaginatedReport")
    remote = f"{DEV}:{row['id']}"
    cli("paginated-report", "compare", "-o", str(source), "-t", remote)

    source.write_text(RDL.replace(">\n<", ">\n<!-- changed -->\n<"), encoding="utf-8")
    cli("paginated-report", "compare", "-o", str(source), "-t", remote, expect=1)
    cli("paginated-report", "deploy", "-o", str(source), "-t", remote, "-s")
    copy = tmp_path / "copy.rdl"
    cli("paginated-report", "download", "-o", remote, "-t", str(copy), "-s")
    assert copy.read_bytes() == source.read_bytes()

    cli("paginated-report", "delete", "-t", remote, "-s")
    assert api.reports(DEV) == []


def test_pbix_with_model(cli, api: Api, tmp_path: Path) -> None:
    source = pbix(tmp_path / "Sales.pbix", "DataModel", "one")
    cli("report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = api.reports(DEV)
    remote = f"{DEV}:{row['id']}"
    assert [item["id"] for item in api.items(DEV, "SemanticModel")] == [row["datasetId"]]

    pbix(source, "DataModel", "two")
    cli("report", "deploy", "-o", str(source), "-t", remote, "-s")
    copy = tmp_path / "copy.pbix"
    cli("report", "download", "-o", remote, "-t", str(copy), "-s")
    assert copy.read_bytes() == source.read_bytes()


def test_pbix_with_live_connection(model: str, cli, api: Api, tmp_path: Path) -> None:
    connections = json.dumps({"Connections": [{"PbiModelDatabaseName": model}]})
    source = pbix(tmp_path / "Thin.pbix", "Connections", connections)
    cli("report", "deploy", "-o", str(source), "-t", DEV, "-s")
    (row,) = api.reports(DEV)
    assert row["datasetId"] == model
    copy = tmp_path / "copy.pbix"
    assert "LiveConnect only" in cli("report", "download", "-o", f"{DEV}:{row['id']}", "-t", str(copy), "-s")
    assert copy.read_bytes() == source.read_bytes()


def test_semantic_model_refresh(model: str, cli, api: Api) -> None:
    target = f"{DEV}:{model}"
    refreshes = f"/v1.0/myorg/groups/{DEV}/datasets/{model}/refreshes"
    assert "refresh completed" in cli("semantic-model", "refresh", "-t", target, "-s")
    assert "refresh started" in cli("semantic-model", "refresh", "-t", target, "-s", "--no-wait")
    assert [row["status"] for row in api.get(refreshes)["value"]] == ["Unknown", "Completed"]
    assert "already executing" in cli("semantic-model", "refresh", "-t", target, "-s", expect=2)


def test_personal_workspace_is_not_a_group(cli) -> None:
    download = ("paginated-report", "download", "-o", f"{MINE}:*", "-t", "out", "-s")
    assert "GroupNotAccessible" in cli(*download, expect=1)
