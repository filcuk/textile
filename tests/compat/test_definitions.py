"""Deploy, compare, overwrite, download and delete each kind through the fabric-tools program."""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from conftest import Api

DEV = "10000000-0000-4000-8000-000000000001"
TEST = "10000000-0000-4000-8000-000000000002"

NOTEBOOK = {
    "nbformat": 4,
    "nbformat_minor": 5,
    "metadata": {"language_info": {"name": "python"}},
    "cells": [
        {"cell_type": "code", "id": "a", "metadata": {}, "execution_count": None, "outputs": [], "source": ["x = 1"]}
    ],
}
GIT_NOTEBOOK = "# Fabric notebook source\n\n# CELL ********************\n\nx = 1\n"


def platform(kind: str) -> dict:
    return {"metadata": {"type": kind, "displayName": "Sample"}, "config": {"version": "2.0"}}


# command, item type, local suffix, files, file to change
KINDS = {
    "notebook": ("notebook", "Notebook", ".ipynb", {"": NOTEBOOK}, ""),
    "notebook-git": (
        "notebook",
        "Notebook",
        ".Notebook",
        {"notebook-content.py": GIT_NOTEBOOK, ".platform": platform("Notebook")},
        "notebook-content.py",
    ),
    "dataflow": (
        "dataflow",
        "Dataflow",
        ".Dataflow",
        {"queryMetadata.json": {"formatVersion": "202502", "name": "Sample"}, "mashup.pq": "section Section1;\n"},
        "mashup.pq",
    ),
    "pipeline": (
        "pipeline",
        "DataPipeline",
        ".DataPipeline",
        {"pipeline-content.json": {"properties": {"activities": []}}, ".platform": platform("DataPipeline")},
        "pipeline-content.json",
    ),
    "udf": (
        "udf",
        "UserDataFunction",
        ".UserDataFunction",
        {
            "definition.json": {"runtime": "PYTHON", "connectedDataSources": [], "functions": []},
            "function_app.py": "import fabric.functions as fn\n",
            "resources/functions.json": {},
        },
        "function_app.py",
    ),
    "environment": (
        "environment",
        "Environment",
        ".Environment",
        {"Setting/Sparkcompute.yml": "runtime_version: 1.3\n"},
        "Setting/Sparkcompute.yml",
    ),
    "variable-library": (
        "variable-library",
        "VariableLibrary",
        ".VariableLibrary",
        {"variables.json": {"variables": []}, "settings.json": {"valueSetsOrder": []}},
        "variables.json",
    ),
    "org-app": ("org-app", "OrgApp", ".OrgApp", {"definition.json": {"elements": []}}, "definition.json"),
    "semantic-model": (
        "semantic-model",
        "SemanticModel",
        ".SemanticModel",
        {"definition.pbism": {"version": "4.0"}, "definition/model.tmdl": "model Model\n"},
        "definition/model.tmdl",
    ),
}


def write(root: Path, files: dict) -> Path:
    for name, content in files.items():
        path = root / name if name else root
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content if isinstance(content, str) else json.dumps(content), encoding="utf-8")
    return root


def change(path: Path) -> None:
    text = path.read_text(encoding="utf-8")
    if path.suffix == ".ipynb":
        text = text.replace("x = 1", "x = 2")
    elif path.suffix == ".json":
        text = json.dumps({**json.loads(text), "description": "changed"})
    else:
        text += "# changed\n"
    path.write_text(text, encoding="utf-8")


def cycle(cli, api: Api, tmp_path: Path, command: str, kind: str, source: Path, edited: str) -> None:
    cli(command, "deploy", "-o", str(source), "-t", TEST, "-n", "Sample", "-s")
    (item,) = api.items(TEST, kind)
    remote = f"{TEST}:{item['id']}"

    # Work from a download, because Fabric adds .platform and some kinds compare it.
    copy = tmp_path / "copy" / source.name
    copy.parent.mkdir()
    cli(command, "download", "-o", remote, "-t", str(copy), "-s")
    cli(command, "compare", "-o", str(copy), "-t", remote)

    change(copy / edited if edited else copy)
    cli(command, "compare", "-o", str(copy), "-t", remote, expect=1)
    cli(command, "deploy", "-o", str(copy), "-t", remote, "-s")
    cli(command, "compare", "-o", str(copy), "-t", remote)

    cli(command, "delete", "-t", remote, "-s")
    assert api.items(TEST, kind) == []


@pytest.mark.parametrize("name", KINDS)
def test_full_cycle(name: str, cli, api: Api, tmp_path: Path) -> None:
    command, kind, suffix, files, edited = KINDS[name]
    source = write(tmp_path / f"Sample{suffix}", files)
    cycle(cli, api, tmp_path, command, kind, source, edited)


def test_notebook_in_both_formats(cli, api: Api, tmp_path: Path) -> None:
    source = write(tmp_path / "Sample.ipynb", {"": NOTEBOOK})
    cli("notebook", "deploy", "-o", str(source), "-t", TEST, "-n", "Sample", "-s")
    (item,) = api.items(TEST, "Notebook")
    remote = f"{TEST}:{item['id']}"

    folder = tmp_path / "Sample.Notebook"
    cli("notebook", "download", "-o", remote, "-t", str(folder), "-s")
    assert "\nx = 1\n" in (folder / "notebook-content.py").read_text(encoding="utf-8")
    cli("notebook", "compare", "-o", str(folder), "-t", remote)

    content = folder / "notebook-content.py"
    content.write_text(content.read_text(encoding="utf-8").replace("x = 1", "x = 2"), encoding="utf-8", newline="\n")
    cli("notebook", "deploy", "-o", str(folder), "-t", remote, "-s")
    copy = tmp_path / "copy.ipynb"
    cli("notebook", "download", "-o", remote, "-t", str(copy), "-s")
    assert [cell["source"] for cell in json.loads(copy.read_text(encoding="utf-8"))["cells"]] == [["x = 2"]]
    cli("notebook", "compare", "-o", str(copy), "-t", remote)


def test_model_in_both_formats(cli, api: Api, tmp_path: Path) -> None:
    table = {
        "name": "T",
        "columns": [{"name": "A", "dataType": "int64", "sourceColumn": "A"}],
        "partitions": [{"name": "T", "mode": "import", "source": {"type": "m", "expression": ["let", "  x = 1", "in", "  x"]}}],
    }
    model = {"name": "M", "compatibilityLevel": 1600, "model": {"culture": "en-US", "tables": [table]}}
    source = write(tmp_path / "Old.SemanticModel", {"definition.pbism": {"version": "4.0"}, "model.bim": model})
    cli("semantic-model", "deploy", "-o", str(source), "-t", TEST, "-n", "Old", "-s")
    (item,) = api.items(TEST, "SemanticModel")
    remote = f"{TEST}:{item['id']}"

    copy = tmp_path / "copy" / "Old.SemanticModel"
    copy.parent.mkdir()
    cli("semantic-model", "download", "-o", remote, "-t", str(copy), "-s")
    assert not (copy / "model.bim").exists()
    text = (copy / "definition/tables/T.tmdl").read_text(encoding="utf-8")
    assert "\tcolumn A\n\t\tdataType: int64\n" in text
    cli("semantic-model", "compare", "-o", str(copy), "-t", remote)
    cli("semantic-model", "deploy", "-o", str(copy), "-t", remote, "-s")
    cli("semantic-model", "compare", "-o", str(copy), "-t", remote)


@pytest.mark.parametrize("name", [name for name in KINDS if name != "semantic-model"])
def test_item_created_without_a_definition(name: str, cli, api: Api, tmp_path: Path) -> None:
    command, kind, suffix, _, _ = KINDS[name]
    item = api.request("POST", f"/v1/workspaces/{TEST}/items", json={"displayName": "Empty", "type": kind})
    remote = f"{TEST}:{item['id']}"
    copy = tmp_path / f"Empty{suffix}"
    cli(command, "download", "-o", remote, "-t", str(copy), "-s")
    cli(command, "compare", "-o", str(copy), "-t", remote)
    cli(command, "deploy", "-o", str(copy), "-t", remote, "-s")
    cli(command, "compare", "-o", str(copy), "-t", remote)


@pytest.mark.parametrize("content", ["definition/report.json", "report.json"], ids=["pbir", "legacy"])
def test_report_cycle(content: str, cli, api: Api, tmp_path: Path) -> None:
    _, _, suffix, files, _ = KINDS["semantic-model"]
    model = write(tmp_path / f"Model{suffix}", files)
    cli("semantic-model", "deploy", "-o", str(model), "-t", DEV, "-n", "Model", "-s")
    (item,) = api.items(DEV, "SemanticModel")
    report = write(
        tmp_path / "Sample.Report",
        {
            "definition.pbir": {
                "version": "4.0",
                "datasetReference": {"byConnection": {"connectionString": f"semanticmodelid={item['id']}"}},
            },
            content: {"config": "{}"},
        },
    )
    cycle(cli, api, tmp_path, "report", "Report", report, content)
    assert api.items(DEV, "SemanticModel") == [item]
