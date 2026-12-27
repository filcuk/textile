"""Small definitions that real Fabric should accept."""

from __future__ import annotations

from typing import Any

PBISM = {"version": "4.0", "settings": {}}


def model(value: str = "1") -> dict[str, Any]:
    """A model that needs no data source."""
    table = {
        "name": "T",
        "columns": [{"type": "calculatedTableColumn", "name": "Value", "dataType": "int64", "sourceColumn": "[Value]"}],
        "partitions": [{"name": "T", "mode": "import", "source": {"type": "calculated", "expression": f"{{ {value} }}"}}],
    }
    bim = {"compatibilityLevel": 1567, "model": {"culture": "en-US", "tables": [table]}}
    return {"definition.pbism": PBISM, "model.bim": bim}


def report(model_id: str) -> dict[str, Any]:
    connection = {"byConnection": {"connectionString": f"semanticmodelid={model_id}"}}
    page = {"name": "ReportSection", "displayName": "Page 1", "width": 1280, "height": 720, "displayOption": 1}
    return {
        "definition.pbir": {"version": "4.0", "datasetReference": connection},
        "report.json": {"config": '{"version":"5.59"}', "sections": [{**page, "config": "{}", "filters": "[]", "visualContainers": []}]},
    }
