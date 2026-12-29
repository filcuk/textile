"""Workspaces, items, errors and paging."""

from __future__ import annotations

import uuid

import samples
from client import Check, Service

# Signed by nobody, and expired in 2020.
EXPIRED = "eyJhbGciOiJub25lIn0.eyJleHAiOjE1Nzc4MzY4MDB9.x"
ANY_TOKEN = "textile accepts any token"


def errors(service: Service) -> None:
    missing = uuid.uuid4()
    service.call("missing workspace", "GET", f"/v1/workspaces/{missing}")
    service.call("items of a missing workspace", "GET", f"/v1/workspaces/{missing}/items")
    service.call("malformed workspace ID", "GET", "/v1/workspaces/abc")
    service.call("bad paging token", "GET", "/v1/workspaces?continuationToken=abc")
    service.call("missing operation", "GET", f"/v1/operations/{missing}")
    service.call("unknown address", "GET", "/v1/textile-check", known="textile says that it does not emulate the address")


def tokens(service: Service) -> None:
    service.call("no token", "GET", "/v1/workspaces", token="")
    service.call("invalid token", "GET", "/v1/workspaces", token="abc", known=ANY_TOKEN)
    service.call("expired token", "GET", "/v1/workspaces", token=EXPIRED, known=ANY_TOKEN)


def invalid_bodies(service: Service) -> None:
    for step, body in {
        "not JSON": "{",
        "empty body": "",
        "no name": {},
        "empty name": {"displayName": ""},
        "name of the wrong type": {"displayName": {}},
        "name that is too long": {"displayName": f"{service.run} {'x' * 300}"},
    }.items():
        service.call(step, "POST", "/v1/workspaces", body)


def workspace_names(service: Service) -> None:
    workspace = service.own_workspace()
    service.call("same name", "POST", "/v1/workspaces", {"displayName": service.run})
    service.call("same name in capitals", "POST", "/v1/workspaces", {"displayName": service.run.upper()})
    service.call("read a workspace", "GET", f"/v1/workspaces/{workspace}")


def unknown_capacity(service: Service) -> None:
    body = {"displayName": f"{service.run} capacity", "capacityId": str(uuid.uuid4())}
    service.call("create", "POST", "/v1/workspaces", body)


def invalid_items(service: Service) -> None:
    items = f"/v1/workspaces/{service.workspace()}/items"
    service.call("missing item", "GET", f"{items}/{uuid.uuid4()}")
    service.call("malformed item ID", "GET", f"{items}/abc")
    service.call("unknown type", "POST", items, {"displayName": f"{service.run} x", "type": "Nothing"})
    service.call("no type", "POST", items, {"displayName": f"{service.run} x"})


def item_without_name(service: Service) -> None:
    service.call("no name", "POST", f"/v1/workspaces/{service.workspace()}/items", {"type": "Notebook"})


def item_names(service: Service) -> None:
    items = f"/v1/workspaces/{service.workspace()}/items"
    service.item("first notebook", "Notebook", "Same")
    service.item("second notebook", "Notebook", "Same")
    service.item("notebook in capitals", "Notebook", "SAME")
    service.item("pipeline of that name", "DataPipeline", "Same")
    other = service.item(None, "Notebook", "Other").id
    service.call("rename to a taken name", "PATCH", f"{items}/{other}", {"displayName": f"{service.run} Same"})
    service.call("read an item", "GET", f"{items}/{other}")


def model_and_report_names(service: Service) -> None:
    model = service.item("first model", "SemanticModel", "Model", samples.model()).id
    service.item("second model", "SemanticModel", "Model", samples.model())
    service.item("first report", "Report", "Report", samples.report(model))
    service.item("second report", "Report", "Report", samples.report(model))


def without_definition(service: Service) -> None:
    service.item("model", "SemanticModel", "Empty model")
    service.item("report", "Report", "Empty report")


def page_size(service: Service) -> None:
    items = f"/v1/workspaces/{service.workspace()}/items"
    for number in range(105):
        service.item(None, "Notebook", f"Page {number}").id
    page = service.call(None, "GET", f"{items}?type=Notebook").json
    service.note("items on the first page", len(page["value"]))
    service.note("paging fields", sorted(page.keys() - {"value"}))


CHECKS = [
    Check("items", "Errors for missing and malformed IDs", errors),
    Check("items", "Missing, invalid and expired tokens", tokens),
    Check("items", "Invalid bodies when creating a workspace", invalid_bodies),
    Check("items", "Taken workspace names", workspace_names),
    Check("items", "Unknown capacity", unknown_capacity),
    Check("items", "Invalid item requests", invalid_items, "items"),
    Check("items", "Item without a name", item_without_name, "whole workspace"),
    Check("items", "Taken item names", item_names, "items"),
    Check("items", "Taken names of models and reports", model_and_report_names, "items"),
    Check("items", "Models and reports without a definition", without_definition, "items"),
    Check("items", "Page size of lists", page_size, "whole workspace", slow=True),
]
