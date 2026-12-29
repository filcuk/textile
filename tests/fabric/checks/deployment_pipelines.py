"""Deployment pipelines, with workspaces and items that the run created."""

from __future__ import annotations

import re
import uuid
from typing import Any

import samples
from client import Answer, Check, Service

PIPELINES = "/v1/deploymentPipelines"
NO_DIRECTORY = "textile has no directory, so it accepts any ID"


class Pipeline:
    def __init__(self, service: Service, name: str, step: str | None = None, stages: int = 3) -> None:
        self.service = service
        body = {
            "displayName": service.name(name),
            "stages": [{"displayName": service.name(f"Stage {number}")} for number in range(stages)],
        }
        created = service.call(step, "POST", PIPELINES, body)
        self.path = f"{PIPELINES}/{created.id}"
        self.stages = [stage["id"] for stage in created.json["stages"]]
        for number, stage in enumerate(self.stages):
            service.cleaner.name_id(stage, f"stage {number}")

    def stage(self, number: int) -> str:
        return f"{self.path}/stages/{self.stages[number]}"

    def assign(self, step: str | None, number: int, workspace: str) -> Answer:
        return self.service.call(step, "POST", f"{self.stage(number)}/assignWorkspace", {"workspaceId": workspace})

    def deploy(self, step: str | None, source: int, target: int, new: str | None = None, **more: Any) -> None:
        body = {"sourceStageId": self.stages[source], "targetStageId": self.stages[target], **more}
        if new:
            body["createdWorkspaceDetails"] = {"name": self.service.name(new)}
        answer = self.service.call(step, "POST", f"{self.path}/deploy", body)
        self.service.finish(step, answer)
        # Shows the ID of a new workspace, which clean-up needs.
        self.service.call(None, "GET", self.stage(target))
        if step and answer.status == 202 and (deployment := answer.headers.get("deployment-id")):
            details = self.service.call(f"{step}: details", "GET", f"{self.path}/operations/{deployment}").json
            steps = ((details or {}).get("executionPlan") or {}).get("steps") or []
            texts = [entry.get("description") or "" for entry in steps]
            self.service.note(f"{step}: steps", [text if re.fullmatch("[A-Za-z]{1,40}", text) else "<other>" for text in texts])


def manage(service: Service) -> None:
    pipeline = Pipeline(service, "Managed", "create")
    service.call("get", "GET", pipeline.path)
    service.call("list", "GET", PIPELINES)
    service.call("rename", "PATCH", pipeline.path, {"displayName": service.name("Renamed")})
    service.call("change nothing", "PATCH", pipeline.path, {})
    service.call("missing pipeline", "GET", f"{PIPELINES}/{uuid.uuid4()}")
    service.call("malformed ID", "GET", f"{PIPELINES}/abc")
    service.call("stages", "GET", f"{pipeline.path}/stages")
    service.call("stage", "GET", pipeline.stage(0))
    service.call("missing stage", "GET", f"{pipeline.path}/stages/{uuid.uuid4()}")
    service.call("rename stage", "PATCH", pipeline.stage(0), {"displayName": service.name("First"), "isPublic": True})
    service.call("stage without a name", "PATCH", pipeline.stage(0), {"isPublic": False})
    service.call("items without a workspace", "GET", f"{pipeline.stage(0)}/items")
    service.call("unassign nothing", "POST", f"{pipeline.stage(0)}/unassignWorkspace")
    service.call("assign nothing", "POST", f"{pipeline.stage(0)}/assignWorkspace", {})
    service.call("no operations", "GET", f"{pipeline.path}/operations")
    service.call("missing operation", "GET", f"{pipeline.path}/operations/{uuid.uuid4()}")
    pipeline.deploy("deploy without workspaces", 0, 1)
    service.call("deploy nothing", "POST", f"{pipeline.path}/deploy", {})

    again = {"displayName": service.name("Renamed"), "stages": [{"displayName": "A"}, {"displayName": "A"}]}
    service.call("same names again", "POST", PIPELINES, again)
    service.call("no name", "POST", PIPELINES, {"stages": again["stages"]})
    service.call("no stages", "POST", PIPELINES, {"displayName": service.name("None")})
    service.call("one stage", "POST", PIPELINES, {"displayName": service.name("One"), "stages": again["stages"][:1]})
    service.call("eleven stages", "POST", PIPELINES, {"displayName": service.name("Many"), "stages": again["stages"][:1] * 11})
    service.call("delete", "DELETE", pipeline.path)
    service.call("delete again", "DELETE", pipeline.path)


def roles(service: Service) -> None:
    path = f"{Pipeline(service, 'Roles', stages=2).path}/roleAssignments"
    mine = service.call(None, "GET", path).json["value"][0]
    service.cleaner.name_id(mine["principal"]["id"], "caller")
    service.call("list", "GET", path)
    caller = {"id": mine["principal"]["id"], "type": mine["principal"]["type"]}
    service.call("add the caller again", "POST", path, {"principal": caller, "role": "Admin"})
    service.call("delete the last admin", "DELETE", f"{path}/{caller['id']}")
    nobody = {"id": str(uuid.uuid4()), "type": "User"}
    service.call("add an unknown user", "POST", path, {"principal": nobody, "role": "Admin"}, known=NO_DIRECTORY)
    service.call("unknown role", "POST", path, {"principal": nobody, "role": "Viewer"})
    service.call("missing assignment", "DELETE", f"{path}/{uuid.uuid4()}")


def without_capacity(service: Service) -> None:
    pipeline = Pipeline(service, "Free")
    workspace = service.call(None, "POST", "/v1/workspaces", {"displayName": service.name("No capacity to deploy")}).id
    pipeline.assign("assign", 0, workspace)


def deploy(service: Service) -> None:
    def workspace(name: str) -> str:
        created = service.call(None, "POST", "/v1/workspaces", {"displayName": service.name(name), "capacityId": service.capacity}).id
        service.wait_for_capacity(created)
        return created

    def items(step: str, number: int) -> None:
        service.call(step, "GET", f"{pipeline.stage(number)}/items")

    pipeline, first, last = Pipeline(service, "Deploy"), workspace("Deploy from"), workspace("Deploy to")
    pipeline.assign(None, 0, first)
    pipeline.deploy("deploy an empty stage", 0, 1, "Deployed nothing")
    notebook = service.item(None, "Notebook", "N", workspace=first).id
    model = service.item(None, "SemanticModel", "M", samples.model(), workspace=first).id
    report = service.item(None, "Report", "R", samples.report(model), workspace=first).id
    service.item(None, "Notebook", "n", workspace=last)

    pipeline.assign("assign the last stage", 2, last)
    pipeline.assign("assign a stage twice", 2, first)
    pipeline.assign("assign a workspace twice", 1, first)
    service.call("delete an assigned workspace", "DELETE", f"/v1/workspaces/{last}")
    service.call("assigned stage", "GET", pipeline.stage(0))
    items("items before", 0)

    pipeline.deploy("deploy past a stage", 0, 2)
    pipeline.deploy("deploy a missing item", 0, 1, "Deployed", items=[{"sourceItemId": str(uuid.uuid4()), "itemType": "Notebook"}])
    pipeline.deploy("deploy a report without its model", 0, 1, "Deployed", items=[{"sourceItemId": report, "itemType": "Report"}])
    pipeline.deploy("deploy one item", 0, 1, "Deployed", items=[{"sourceItemId": notebook, "itemType": "Notebook"}], note="Go")
    pipeline.deploy("deploy all", 0, 1)
    pipeline.deploy("deploy all again", 0, 1)
    items("items of the source", 0)
    items("items of the target", 1)

    renamed = f"/v1/workspaces/{first}/items/{notebook}"
    service.call(None, "PATCH", renamed, {"displayName": service.name("Renamed"), "description": "Changed"})
    pipeline.deploy("deploy a renamed item", 0, 1)
    items("items after renaming", 1)
    pipeline.deploy("deploy to the last stage", 1, 2)
    items("items of the last stage", 2)
    pipeline.deploy("deploy back to a full stage", 1, 0)
    service.call("operations", "GET", f"{pipeline.path}/operations")

    service.call("unassign", "POST", f"{pipeline.stage(2)}/unassignWorkspace")
    items("items after unassigning", 1)
    pipeline.assign("assign again", 2, last)
    items("items after assigning again", 1)


CHECKS = [
    Check("deployment_pipelines", "Pipelines and stages", manage),
    Check("deployment_pipelines", "Role assignments of a pipeline", roles),
    Check("deployment_pipelines", "Assigning a workspace without a capacity", without_capacity),
    Check("deployment_pipelines", "Deploying between stages", deploy, "capacity"),
]
