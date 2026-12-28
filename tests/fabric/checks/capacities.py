"""Capacities, and moving a workspace between them."""

from __future__ import annotations

import uuid

from client import CannotContinue, Check, Service


def errors(service: Service) -> None:
    service.call("missing capacity", "GET", f"/v1/capacities/{uuid.uuid4()}")
    service.call("malformed capacity ID", "GET", "/v1/capacities/abc")
    service.call("list", "GET", "/v1/capacities")


def without_capacity(service: Service) -> None:
    workspace = f"/v1/workspaces/{service.own_workspace()}"
    service.call("assign to a missing capacity", "POST", f"{workspace}/assignToCapacity", {"capacityId": str(uuid.uuid4())})
    service.call("assign without an ID", "POST", f"{workspace}/assignToCapacity", {})


def read_capacity(service: Service) -> None:
    workspace = service.call(None, "GET", f"/v1/workspaces/{service.workspace()}").json
    service.note("workspace has a region", "capacityRegion" in workspace)
    if "capacityId" not in workspace:
        raise CannotContinue("the workspace has no capacity")
    capacity = service.call(None, "GET", f"/v1/capacities/{workspace['capacityId']}")
    service.note("status", capacity.status)
    # Only for Azure resources, which textile has none of.
    service.note("fields", sorted(capacity.json.keys() - {"azureResourceId"}))


def move(service: Service) -> None:
    workspace = service.call(None, "POST", "/v1/workspaces", {"displayName": f"{service.run} moving"}).id
    path = f"/v1/workspaces/{workspace}"
    service.call("unassign without a capacity", "POST", f"{path}/unassignFromCapacity")
    service.call("assign", "POST", f"{path}/assignToCapacity", {"capacityId": service.capacity})
    service.wait_for_capacity(workspace)
    service.call("assign again", "POST", f"{path}/assignToCapacity", {"capacityId": service.capacity})
    service.wait_for_capacity(workspace)
    service.call("assigned", "GET", path)
    body = {"displayName": f"{service.run} N", "type": "Notebook"}
    service.finish(None, service.call(None, "POST", f"{path}/items", body))
    service.call("unassign with a notebook", "POST", f"{path}/unassignFromCapacity")
    service.call("afterwards", "GET", path)


CHECKS = [
    Check("capacities", "Errors of capacities", errors),
    Check("capacities", "Assigning without a valid capacity", without_capacity),
    Check("capacities", "Fields of a capacity", read_capacity, "items"),
    Check("capacities", "Move a workspace to a capacity and back", move, "capacity"),
]
