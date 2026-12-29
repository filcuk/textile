"""Workspace roles. These never give access to a real account other than the caller's own."""

from __future__ import annotations

import uuid

from client import CannotContinue, Check, Service

NO_DIRECTORY = "textile has no directory, so it accepts any ID"


def roles(service: Service) -> None:
    path = f"/v1/workspaces/{service.own_workspace()}/roleAssignments"
    found = service.call(None, "GET", path).json
    if not isinstance(found, dict) or len(found.get("value", [])) != 1:
        raise CannotContinue("the new workspace does not have exactly one role assignment")
    mine = found["value"][0]
    service.cleaner.name_id(mine["principal"]["id"], "caller")
    service.cleaner.name_id(mine["id"], "assignment")
    service.note("assignment has the ID of the principal", mine["id"] == mine["principal"]["id"])
    service.call("list", "GET", path)

    caller = {"id": mine["principal"]["id"], "type": mine["principal"]["type"]}
    service.call("add the caller again", "POST", path, {"principal": caller, "role": "Viewer"})
    service.call("change the last admin", "PATCH", f"{path}/{mine['id']}", {"role": "Viewer"})
    service.call("keep the role of the last admin", "PATCH", f"{path}/{mine['id']}", {"role": "Admin"})
    service.call("delete the last admin", "DELETE", f"{path}/{mine['id']}")
    service.call("missing assignment", "GET", f"{path}/{uuid.uuid4()}")
    service.call("malformed assignment ID", "GET", f"{path}/abc")

    nobody = {"id": str(uuid.uuid4()), "type": "User"}
    service.call("add an unknown user", "POST", path, {"principal": nobody, "role": "Viewer"}, known=NO_DIRECTORY)
    service.call("unknown role", "POST", path, {"principal": nobody, "role": "Owner"})
    service.call("unknown principal type", "POST", path, {"principal": {**nobody, "type": "Robot"}, "role": "Viewer"})
    service.call("no principal", "POST", path, {"role": "Viewer"})
    service.call("no body", "POST", path, {})


CHECKS = [
    Check("roles", "Role assignments of a workspace", roles),
]
