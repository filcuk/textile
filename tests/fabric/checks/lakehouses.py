"""Lakehouses and their SQL endpoints."""

from __future__ import annotations

import base64
import json
import time

from client import MAX_WAIT, CannotContinue, Check, Service, definition

SCHEMAS = {"creationPayload": {"enableSchemas": True}}
METADATA = "lakehouse.metadata.json"


def create(service: Service, step: str | None, name: str, **more: object) -> str:
    """Creates a lakehouse through its own address, and returns its ID."""
    path = f"/v1/workspaces/{service.workspace()}/lakehouses"
    body = {"displayName": service.name(name, "Lakehouse"), **more}
    created = service.finish(step, service.call(step, "POST", path, body)).id
    service.cleaner.name_id(created, f"lakehouse {name.lower()}")
    return created


def endpoint(service: Service, lakehouse: str) -> str:
    """Waits for the SQL endpoint, which may take a while, and returns its ID."""
    path = f"/v1/workspaces/{service.workspace()}/lakehouses/{lakehouse}"
    end = time.monotonic() + MAX_WAIT
    while time.monotonic() < end:
        body = service.call(None, "GET", path).json
        found = ((body or {}).get("properties") or {}).get("sqlEndpointProperties") or {}
        if found.get("provisioningStatus") in ("Success", "Failed") and found.get("id"):
            service.cleaner.name_id(found["id"], f"endpoint of {lakehouse_label(service, lakehouse)}")
            return found["id"]
        time.sleep(0.2 if service.url else 10)
    raise CannotContinue("the SQL endpoint was not ready in time")


def lakehouse_label(service: Service, lakehouse: str) -> str:
    return service.cleaner.ids[lakehouse.lower()].strip("<>")


def read_definition(service: Service, step: str, lakehouse: str) -> None:
    """Records the paths of all parts, and the contents of those without names or IDs of items."""
    path = f"/v1/workspaces/{service.workspace()}/lakehouses/{lakehouse}/getDefinition"
    answer = service.finish(step, service.call(step, "POST", path))
    parts = ((answer.json or {}).get("definition") or {}).get("parts", [])
    contents = {}
    for part in parts:
        if part["path"] != ".platform":
            text = base64.b64decode(part["payload"]).decode("utf-8-sig")
            try:
                text = json.dumps(json.loads(text), sort_keys=True)
            except ValueError:
                pass
            contents[part["path"]] = service.cleaner.text(text)
    service.note(f"{step}: parts", sorted(part["path"] for part in parts))
    service.note(f"{step}: contents", contents)


def basics(service: Service) -> None:
    workspace = f"/v1/workspaces/{service.workspace()}"
    lakehouse = create(service, "create", "Basic")
    sql = endpoint(service, lakehouse)
    read = service.call("read", "GET", f"{workspace}/lakehouses/{lakehouse}")
    properties = read.json["properties"]
    service.note("the paths use IDs", all(lakehouse in properties[key].lower() for key in ("oneLakeTablesPath", "oneLakeFilesPath")))
    service.call("list", "GET", f"{workspace}/lakehouses")
    service.call("read as an item", "GET", f"{workspace}/items/{lakehouse}")
    service.call("read the SQL endpoint", "GET", f"{workspace}/items/{sql}")
    read_definition(service, "definition", lakehouse)
    new = service.name("Renamed", "Lakehouse")
    service.call("rename", "PATCH", f"{workspace}/lakehouses/{lakehouse}", {"displayName": new})
    service.call("SQL endpoint after renaming", "GET", f"{workspace}/items/{sql}")


def schemas(service: Service) -> None:
    workspace = f"/v1/workspaces/{service.workspace()}"
    lakehouse = create(service, "create", "Schemas", **SCHEMAS)
    endpoint(service, lakehouse)
    service.call("read", "GET", f"{workspace}/lakehouses/{lakehouse}")
    read_definition(service, "definition", lakehouse)
    for step, metadata in (("update", {"defaultSchema": "dbo"}), ("remove the schemas", {})):
        body = {"definition": definition({METADATA: metadata}, "LakehouseDefinitionV1")}
        service.finish(step, service.call(step, "POST", f"{workspace}/lakehouses/{lakehouse}/updateDefinition", body))
    read_definition(service, "definition after updates", lakehouse)

    given = {"definition": definition({METADATA: {"defaultSchema": "dbo"}}, "LakehouseDefinitionV1")}
    for step, name, more in (
        ("schemas false", "No_schemas", {"creationPayload": {"enableSchemas": False}}),
        ("empty payload", "Empty_payload", {"creationPayload": {}}),
        ("definition with a schema", "Defined", given),
        ("payload and definition", "Both", {**SCHEMAS, **given}),
    ):
        body = {"displayName": service.name(name, "Lakehouse"), **more}
        service.finish(step, service.call(step, "POST", f"{workspace}/lakehouses", body))


def names(service: Service) -> None:
    path = f"/v1/workspaces/{service.workspace()}/lakehouses"
    start = service.name("", "Lakehouse")
    for step, name in (
        ("hyphens and a space", f"{service.run} Lake"),
        ("space", f"{start}a b"),
        ("hyphen", f"{start}a-b"),
        ("dot", f"{start}a.b"),
        ("accent", f"{start}\u00e9"),
        ("123 characters", start.ljust(123, "x")),
        ("124 characters", start.ljust(124, "y")),
    ):
        service.finish(step, service.call(step, "POST", path, {"displayName": name}))


def endpoints(service: Service) -> None:
    """Changes SQL endpoints on their own. Their IDs are not ours to change in an existing workspace."""
    workspace = f"/v1/workspaces/{service.workspace()}"
    lakehouse = create(service, None, "Parent")
    sql = endpoint(service, lakehouse)
    folder = service.call(None, "POST", f"{workspace}/folders", {"displayName": f"{service.run} Lakehouses"}).id
    service.cleaner.name_id(folder, "folder")
    target = {"targetFolderId": folder}
    service.call("move only the SQL endpoint", "POST", f"{workspace}/items/{sql}/move", target)
    service.call("move the lakehouse", "POST", f"{workspace}/items/{lakehouse}/move", target)
    service.call("SQL endpoint after moving", "GET", f"{workspace}/items/{sql}")
    service.call("move both", "POST", f"{workspace}/items/bulkMove", {"items": [sql, lakehouse]})
    service.call("rename the SQL endpoint", "PATCH", f"{workspace}/items/{sql}", {"displayName": service.name("Other", "Lakehouse")})
    service.call("delete the SQL endpoint", "DELETE", f"{workspace}/items/{sql}")
    service.call("delete the lakehouse", "DELETE", f"{workspace}/lakehouses/{lakehouse}")
    end = time.monotonic() + 60
    while service.call(None, "GET", f"{workspace}/items/{sql}").status == 200 and time.monotonic() < end:
        time.sleep(0.2 if service.url else 5)
    service.call("SQL endpoint after deleting", "GET", f"{workspace}/items/{sql}")


def maintenance(service: Service) -> None:
    lakehouse = create(service, None, "Maintained")
    for step, body in (
        ("no data", None),
        ("no table", {"executionData": {"optimizeSettings": {"vOrder": True}}}),
        ("invalid retention", {"executionData": {"tableName": "t", "vacuumSettings": {"retentionPeriod": "7 days"}}}),
        ("missing table", {"executionData": {"tableName": "missing", "optimizeSettings": {"vOrder": True}}}),
    ):
        service.job(step, lakehouse, "TableMaintenance", body)


CHECKS = [
    Check("lakehouses", "Create, read and rename a lakehouse", basics, "items"),
    Check("lakehouses", "Lakehouses with schemas", schemas, "items"),
    Check("lakehouses", "Names of lakehouses", names, "items"),
    Check("lakehouses", "SQL endpoints on their own", endpoints, "capacity"),
    Check("lakehouses", "Settings of table maintenance", maintenance, "items", jobs=True),
]
