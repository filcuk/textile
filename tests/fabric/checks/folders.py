"""Folders, and items inside them. Folders are only created in workspaces of this script, never in an existing one."""

from __future__ import annotations

import uuid

import samples
from client import Check, Service, definition


def folder(service: Service, name: str, parent: str | None = None) -> str:
    """Creates a folder. Its name starts with the run, like that of every other object."""
    body = {"displayName": f"{service.run} {name}", **({"parentFolderId": parent} if parent else {})}
    created = service.call(None, "POST", f"/v1/workspaces/{service.own_workspace()}/folders", body).id
    service.cleaner.name_id(created, f"folder {name.lower()}")
    return created


def basics(service: Service) -> None:
    folders = f"/v1/workspaces/{service.own_workspace()}/folders"
    top = folder(service, "Top")
    body = {"displayName": f"{service.run} Inner", "parentFolderId": top}
    inner = service.call(None, "POST", folders, body)
    service.cleaner.name_id(inner.id, "folder inner")
    service.call("same name", "POST", folders, body)
    service.call("same name in capitals", "POST", folders, {**body, "displayName": body["displayName"].upper()})
    service.call("read a top folder", "GET", f"{folders}/{top}")
    service.call("read an inner folder", "GET", f"{folders}/{inner.id}")
    service.call("list below a folder", "GET", f"{folders}?rootFolderId={top}")
    service.call("rename", "PATCH", f"{folders}/{inner.id}", {"displayName": f"{service.run} INNER"})
    service.call("delete a folder with a folder", "DELETE", f"{folders}/{top}")
    service.call("move into itself", "POST", f"{folders}/{top}/move", {"targetFolderId": top})
    service.call("move into an inner folder", "POST", f"{folders}/{top}/move", {"targetFolderId": inner.id})
    service.call("move to the top", "POST", f"{folders}/{inner.id}/move", {})
    service.call("move without a body", "POST", f"{folders}/{inner.id}/move")
    service.call("delete", "DELETE", f"{folders}/{inner.id}")


def errors(service: Service) -> None:
    folders = f"/v1/workspaces/{service.own_workspace()}/folders"
    missing = str(uuid.uuid4())
    service.call("missing folder", "GET", f"{folders}/{missing}")
    service.call("malformed folder ID", "GET", f"{folders}/abc")
    service.call("list below a missing folder", "GET", f"{folders}?rootFolderId={missing}")
    service.call("invalid recursive", "GET", f"{folders}?recursive=maybe")
    service.call("missing parent", "POST", folders, {"displayName": f"{service.run} X", "parentFolderId": missing})
    service.call("no name", "POST", folders, {})
    for name in ("a.b", "a/b", "a\\b", "a%b", "a ", "a" * 300):
        service.call(f"name {name[:5]!r}", "POST", folders, {"displayName": f"{service.run} {name}"})


def depth(service: Service) -> None:
    folders = f"/v1/workspaces/{service.own_workspace()}/folders"
    parent = None
    for level in range(1, 13):
        body = {"displayName": f"{service.run} Level {level}", **({"parentFolderId": parent} if parent else {})}
        answer = service.call(None, "POST", folders, body)
        if answer.status != 201:
            service.note("deepest level", level - 1)
            service.note("status of the next", answer.status)
            service.note("error of the next", answer.json.get("errorCode"))
            return
        parent = answer.id
    service.note("deepest level", "more than 12")


def items(service: Service) -> None:
    workspace = f"/v1/workspaces/{service.own_workspace()}"
    a, b = folder(service, "Items A"), folder(service, "Items B")

    def create(step: str | None, name: str, kind: str, target: str, parts: dict | None = None) -> str | None:
        body = {"displayName": f"{service.run} {name}", "type": kind, "folderId": target}
        if parts:
            body["definition"] = definition(parts)
        answer = service.finish(step, service.call(step, "POST", f"{workspace}/items", body))
        found = answer.json.get("id") if isinstance(answer.json, dict) else None
        if found:
            service.cleaner.name_id(found, name.lower())
        return found

    notebook = create("notebook in a folder", "In folder", "Notebook", a)
    create("same name in another folder", "In folder", "Notebook", b)
    create("dataflow in a folder", "Flow", "Dataflow", a)
    create("model in a folder", "Model in folder", "SemanticModel", a, samples.model())
    create("missing folder", "Lost", "Notebook", str(uuid.uuid4()))
    service.call("list one folder", "GET", f"{workspace}/items?rootFolderId={a}&recursive=false&type=Notebook")
    service.call("read", "GET", f"{workspace}/items/{notebook}")
    service.call("delete a folder with items", "DELETE", f"{workspace}/folders/{a}")
    service.call("move", "POST", f"{workspace}/items/{notebook}/move", {"targetFolderId": b})
    service.call("move to the same folder", "POST", f"{workspace}/items/{notebook}/move", {"targetFolderId": b})
    service.call("move to a missing folder", "POST", f"{workspace}/items/{notebook}/move", {"targetFolderId": str(uuid.uuid4())})
    service.call("move several", "POST", f"{workspace}/items/bulkMove", {"items": [notebook], "targetFolderId": a})
    service.call("move an item twice", "POST", f"{workspace}/items/bulkMove", {"items": [notebook, notebook]})
    service.call("move a missing item too", "POST", f"{workspace}/items/bulkMove", {"items": [notebook, str(uuid.uuid4())]})
    service.call("move none", "POST", f"{workspace}/items/bulkMove", {"items": []})
    service.call("move back to the top", "POST", f"{workspace}/items/{notebook}/move", {})


CHECKS = [
    Check("folders", "Create, read, rename, move and delete", basics),
    Check("folders", "Errors of folders", errors),
    Check("folders", "Depth of folders", depth),
    Check("folders", "Items in folders", items, "capacity"),
]
