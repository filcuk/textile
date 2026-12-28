"""Tables of a lakehouse, made by writing their files."""

from __future__ import annotations

import json
import time
import uuid

from checks.onelake import Files
from client import Check, Service

LOG = "_delta_log/00000000000000000000.json"


def delta_log() -> str:
    """The transaction log of an empty Delta table with one column."""
    columns = {"type": "struct", "fields": [{"name": "id", "type": "integer", "nullable": True, "metadata": {}}]}
    metadata = {
        "id": str(uuid.uuid4()), "format": {"provider": "parquet", "options": {}}, "schemaString": json.dumps(columns),
        "partitionColumns": [], "configuration": {}, "createdTime": 1700000000000,
    }  # fmt: skip
    return "\n".join(map(json.dumps, ({"protocol": {"minReaderVersion": 1, "minWriterVersion": 2}}, {"metaData": metadata})))


def listed(service: Service, files: Files, step: str, query: str = "", expected: int = 0) -> str | None:
    """Records the tables, once there are as many as expected or two minutes have passed. All of them are ours."""
    path = f"/v1/workspaces/{service.workspace()}/lakehouses/{files.lakehouse}/tables{query}"
    end = time.monotonic() + (5 if service.url else 120)
    while True:
        answer = service.call(None, "GET", path)
        body = answer.json if isinstance(answer.json, dict) else {}
        tables = body.get("data", [])
        if len(tables) >= expected or time.monotonic() > end:
            break
        time.sleep(0.2 if service.url else 10)
    service.note(f"{step}: status", answer.status)
    service.note(step, [{key: service.cleaner.text(str(value)) for key, value in table.items() if key != "location"} for table in tables])
    service.note(f"{step}: locations", [service.cleaner.text(table["location"].split("/", 3)[-1]) for table in tables])
    return body.get("continuationToken")


def listing(service: Service) -> None:
    files = Files(service, "Tables")
    listed(service, files, "empty lakehouse")
    files.write("/Files/other/x.txt", "x")
    for name in ("second", "first"):
        files.write(f"/Tables/{name}/{LOG}", delta_log())
    files.write("/Tables/plain/x.txt", "x")
    files.write(f"/Tables/broken/{LOG}", "{}")
    listed(service, files, "tables", expected=2)
    if token := listed(service, files, "first page", "?maxResults=1", expected=1):
        listed(service, files, "next page", f"?maxResults=1&continuationToken={token}")
    path = f"/v1/workspaces/{service.workspace()}/lakehouses/{files.lakehouse}/tables"
    for value in ("0", "101", "x"):
        service.call(f"maxResults={value}", "GET", f"{path}?maxResults={value}")


def with_schemas(service: Service) -> None:
    path = f"/v1/workspaces/{service.workspace()}/lakehouses"
    body = {"displayName": service.name("Table schemas", "Lakehouse"), "creationPayload": {"enableSchemas": True}}
    lakehouse = service.finish(None, service.call(None, "POST", path, body)).id
    service.cleaner.name_id(lakehouse, "lakehouse with schemas")
    service.call("list", "GET", f"{path}/{lakehouse}/tables")


def maintenance(service: Service) -> None:
    files = Files(service, "Maintained table")
    files.write(f"/Tables/kept/{LOG}", delta_log())
    listed(service, files, "table", expected=1)
    data = {"tableName": "kept", "optimizeSettings": {"vOrder": True}, "vacuumSettings": {"retentionPeriod": "7:01:00:00"}}
    service.job("maintain", files.lakehouse, "TableMaintenance", {"executionData": data})


CHECKS = [
    Check("tables", "List tables", listing, "items"),
    Check("tables", "List tables of a lakehouse with schemas", with_schemas, "items"),
    Check("tables", "Maintain a table", maintenance, "items", jobs=True),
]
