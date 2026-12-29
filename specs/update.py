"""Downloads Microsoft's API specifications and keeps only what textile emulates.

Run from anywhere with: python specs/update.py
Change the commits below to move to newer specifications.
"""

from __future__ import annotations

import json
import posixpath
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).parent

FABRIC = ("microsoft/fabric-rest-api-specs", "13c6764e0b2e213b8a3df5ce58b04bbff841aa56", "LICENSE.txt")
POWER_BI = ("microsoft/PowerBI-CSharp", "feb3439a39a0a96fddf389c5a80aac53082fec34", "license.txt")

CORE = {
    "/capacities": "get",
    "/capacities/{}": "get",
    "/workspaces": "get post",
    "/workspaces/{}": "get patch delete",
    "/workspaces/{}/assignToCapacity": "post",
    "/workspaces/{}/unassignFromCapacity": "post",
    "/workspaces/{}/roleAssignments": "get post",
    "/workspaces/{}/roleAssignments/{}": "get patch delete",
    "/workspaces/{}/folders": "get post",
    "/workspaces/{}/folders/{}": "get patch delete",
    "/workspaces/{}/folders/{}/move": "post",
    "/workspaces/{}/items": "get post",
    "/workspaces/{}/items/bulkMove": "post",
    "/workspaces/{}/items/{}/move": "post",
    "/workspaces/{}/items/{}": "get patch delete",
    "/workspaces/{}/items/{}/getDefinition": "post",
    "/workspaces/{}/items/{}/updateDefinition": "post",
    "/workspaces/{}/items/{}/jobs/{}/instances": "post",
    "/workspaces/{}/items/{}/jobs/instances": "get",
    "/workspaces/{}/items/{}/jobs/instances/{}": "get",
    "/workspaces/{}/items/{}/jobs/instances/{}/cancel": "post",
    "/workspaces/{}/items/{}/jobs/{}/schedules": "get post",
    "/workspaces/{}/items/{}/jobs/{}/schedules/{}": "get patch delete",
    "/workspaces/{}/git/connection": "get",
    "/workspaces/{}/git/connect": "post",
    "/workspaces/{}/git/disconnect": "post",
    "/workspaces/{}/git/myGitCredentials": "get patch",
    "/workspaces/{}/git/initializeConnection": "post",
    "/workspaces/{}/git/status": "get",
    "/workspaces/{}/git/commitToGit": "post",
    "/workspaces/{}/git/updateFromGit": "post",
    "/deploymentPipelines": "get post",
    "/deploymentPipelines/{}": "get patch delete",
    "/deploymentPipelines/{}/roleAssignments": "get post",
    "/deploymentPipelines/{}/roleAssignments/{}": "delete",
    "/deploymentPipelines/{}/stages": "get",
    "/deploymentPipelines/{}/stages/{}": "get patch",
    "/deploymentPipelines/{}/stages/{}/items": "get",
    "/deploymentPipelines/{}/stages/{}/assignWorkspace": "post",
    "/deploymentPipelines/{}/stages/{}/unassignWorkspace": "post",
    "/deploymentPipelines/{}/operations": "get",
    "/deploymentPipelines/{}/operations/{}": "get",
    "/deploymentPipelines/{}/deploy": "post",
    "/operations/{}": "get",
    "/operations/{}/result": "get",
}
TYPED = {
    "/workspaces/{}/*": "get post",
    "/workspaces/{}/*/{}": "get patch delete",
    "/workspaces/{}/*/{}/getDefinition": "post",
    "/workspaces/{}/*/{}/updateDefinition": "post",
    "/workspaces/{}/*/{}/jobs/execute/instances": "get post",
    "/workspaces/{}/*/{}/jobs/execute/instances/{}": "get",
    "/workspaces/{}/*/{}/jobs/execute/schedules": "get post",
    "/workspaces/{}/*/{}/jobs/execute/schedules/{}": "get patch delete",
    "/workspaces/{}/*/{}/jobs/applyChanges/schedules": "post",
    "/workspaces/{}/*/{}/jobs/applyChanges/instances": "post",
    "/workspaces/{}/*/{}/jobs/tableMaintenance/instances": "post",
    "/workspaces/{}/*/{}/tables": "get",
}
COLLECTIONS = {
    "dataPipeline": "dataPipelines",
    "dataflow": "dataflows",
    "environment": "environments",
    "lakehouse": "lakehouses",
    "notebook": "notebooks",
    "orgApp": "orgApps",
    "report": "reports",
    "semanticModel": "semanticModels",
    "userDataFunction": "userDataFunctions",
    "variableLibrary": "variableLibraries",
}
POWER_BI_ITEMS = {
    "/datasets": "get",
    "/datasets/{}": "get delete",
    "/datasets/{}/refreshes": "get post",
    "/datasets/{}/refreshes/{}": "get delete",
    "/reports": "get",
    "/reports/{}": "get delete",
    "/reports/{}/Export": "get",
    "/imports": "get post",
    "/imports/{}": "get",
}
POWER_BI_PATHS = {
    "/groups": "get post",
    "/groups/{}": "get patch delete",
    "/groups/{}/dataflows": "get",
    "/groups/{}/dataflows/{}": "get delete",
    **POWER_BI_ITEMS,
    **{f"/groups/{{}}{path}": methods for path, methods in POWER_BI_ITEMS.items()},
}
SCHEMA_KEYS = (
    "type", "format", "enum", "required", "properties", "items", "allOf", "additionalProperties", "minimum", "maximum",
)


class Source:
    """One repository at a fixed commit. Schemas are collected by name as they are referenced."""

    def __init__(self, repository: str, commit: str, license_path: str) -> None:
        self.root = f"https://raw.githubusercontent.com/{repository}/{commit}/"
        self.result: dict = {"source": f"https://github.com/{repository}", "commit": commit, "paths": {}, "definitions": {}}
        self.license_path = license_path
        self.files: dict[str, dict] = {}

    def text(self, path: str) -> str:
        with urllib.request.urlopen(self.root + path, timeout=60) as response:
            return response.read().decode("utf-8-sig")

    def file(self, path: str) -> dict:
        if path not in self.files:
            self.files[path] = json.loads(self.text(path))
        return self.files[path]

    def schema(self, schema: dict, base: str) -> dict:
        if reference := schema.get("$ref"):
            path, pointer = reference.split("#")
            path = posixpath.normpath(posixpath.join(posixpath.dirname(base), path)) if path else base
            # Some references spell this folder with a capital, which only works where case does not matter.
            path = path.replace("Common/", "common/")
            name = pointer.removeprefix("/definitions/")
            # Files repeat names, so each schema is stored under its file as well.
            key = f"{path.removesuffix('.json').replace('/', '.')}.{name}"
            if key not in self.result["definitions"]:
                self.result["definitions"][key] = {}
                self.result["definitions"][key] = self.definition(name, path)
            return {"$ref": key}
        trimmed = {key: schema[key] for key in SCHEMA_KEYS if key in schema}
        if "properties" in trimmed:
            trimmed["properties"] = {name: self.schema(value, base) for name, value in trimmed["properties"].items()}
        if "allOf" in trimmed:
            trimmed["allOf"] = [self.schema(value, base) for value in trimmed["allOf"]]
        for key in ("items", "additionalProperties"):
            if isinstance(trimmed.get(key), dict):
                trimmed[key] = self.schema(trimmed[key], base)
        return trimmed

    def definition(self, name: str, path: str) -> dict:
        """A named schema, with the ones that extend it when a property tells them apart."""
        definitions = self.file(path)["definitions"]
        trimmed = self.schema(definitions[name], path)
        if discriminator := definitions[name].get("discriminator"):
            variants = {
                other["x-ms-discriminator-value"]: self.schema({"$ref": f"#/definitions/{other_name}"}, path)
                for other_name, other in definitions.items()
                if "x-ms-discriminator-value" in other
                and {"$ref": f"#/definitions/{name}"} in other.get("allOf", [])
            }
            trimmed |= {"discriminator": discriminator, "variants": variants}
        return trimmed

    def add(self, path: str, wanted: dict[str, str], prefix: str) -> None:
        for template, operations in self.file(path)["paths"].items():
            base = self.file(path).get("basePath", "")
            template = template.split("?")[0]
            shape = "/".join("{}" if part.startswith("{") else part for part in template.removeprefix(prefix).split("/"))
            for method in wanted.get(shape, "").split():
                if method not in operations:
                    continue
                self.result["paths"].setdefault(base + template, {})[method] = {
                    status: {
                        "headers": sorted(response.get("headers", {})),
                        "schema": self.schema(response["schema"], path) if "schema" in response else None,
                    }
                    for status, response in operations[method]["responses"].items()
                }

    def save(self, name: str) -> None:
        self.result["definitions"] = dict(sorted(self.result["definitions"].items()))
        write(HERE / f"{name}.json", json.dumps(self.result, indent=1))
        write(HERE / f"{name}.LICENSE.txt", self.text(self.license_path))


def write(path: Path, text: str) -> None:
    lines = [line.rstrip() for line in text.strip().splitlines()]
    path.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")


def main() -> None:
    fabric = Source(*FABRIC)
    paths = ["platform/swagger.json", *(f"{folder}/swagger.json" for folder in COLLECTIONS)]
    with ThreadPoolExecutor() as pool:
        list(pool.map(fabric.file, paths))
    fabric.add("platform/swagger.json", CORE, "")
    for folder, collection in COLLECTIONS.items():
        wanted = {path.replace("*", collection): methods for path, methods in TYPED.items()}
        fabric.add(f"{folder}/swagger.json", wanted, "")
    fabric.save("fabric")

    power_bi = Source(*POWER_BI)
    power_bi.add("sdk/swaggers/swagger.json", POWER_BI_PATHS, "/v1.0/myorg")
    power_bi.save("powerbi")


if __name__ == "__main__":
    main()
