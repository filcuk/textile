"""Files of a lakehouse in OneLake. Each check has a lakehouse of its own."""

from __future__ import annotations

import urllib.parse
import uuid

from client import Answer, Check, Service


class Files:
    """Calls OneLake below one new lakehouse, by ID."""

    def __init__(self, service: Service, name: str) -> None:
        self.service = service
        self.name = service.name(name, "Lakehouse")
        self.lakehouse = service.item(None, "Lakehouse", name).id
        self.root = f"/{service.workspace()}/{self.lakehouse}"

    def call(self, step: str | None, method: str, path: str, body: str | None = None, **headers: str) -> Answer:
        named = {name.replace("_", "-"): value for name, value in headers.items()}
        return self.service.call(step, method, self.root + path, body, api="onelake", headers=named or None)

    def write(self, path: str, text: str) -> None:
        for method, query, body in (
            ("PUT", "resource=file", None), ("PATCH", "action=append&position=0", text), ("PATCH", f"action=flush&position={len(text)}", None),
        ):  # fmt: skip
            self.call(None, method, f"{path}?{query}", body)

    def list(self, step: str, directory: str = "/Files", **options: object) -> Answer:
        """Records the names, and the fields that do not name anybody. All of it is in our own lakehouse."""
        query = {"resource": "filesystem", "recursive": "true", "directory": self.lakehouse + directory, **options}
        path = f"/{self.service.workspace()}?{urllib.parse.urlencode(query)}"
        answer = self.service.call(None, "GET", path, api="onelake")
        entries = answer.json.get("paths", []) if isinstance(answer.json, dict) else []
        clean = self.service.cleaner.text
        fields = ("name", "isDirectory", "contentLength", "owner", "group", "permissions")
        self.service.note(step, [{field: clean(str(entry[field])) for field in fields if field in entry} for entry in entries])
        self.service.note(f"{step}: status and other fields", [answer.status, sorted({key for entry in entries for key in entry} - set(fields))])
        return answer


def basics(service: Service) -> None:
    files = Files(service, "Basics")
    files.call("create", "PUT", "/Files/new/x.txt?resource=file", x_ms_properties="a=MQ==", x_ms_owner="nobody")
    files.call("append", "PATCH", "/Files/new/x.txt?action=append&position=0", "abc")
    files.call("properties before flush", "HEAD", "/Files/new/x.txt")
    files.call("flush", "PATCH", "/Files/new/x.txt?action=flush&position=3")
    files.call("properties", "HEAD", "/Files/new/x.txt")
    files.call("status", "HEAD", "/Files/new/x.txt?action=getStatus")
    files.call("access control", "HEAD", "/Files/new/x.txt?action=getAccessControl")
    files.call("properties of a folder", "HEAD", "/Files/new")
    files.call("properties of a fixed folder", "HEAD", "/Files")
    files.call("properties of the item", "HEAD", "")
    for step, header in (("whole", ""), ("range", "bytes=1-1"), ("range beyond the end", "bytes=3-")):
        answer = files.call(step, "GET", "/Files/new/x.txt", **({"Range": header} if header else {}))
        service.note(f"{step}: length", len(answer.content) if answer.status < 300 else None)
    files.write("/Files/new-b.txt", "x")
    files.list("list")
    files.list("list one level", recursive="false")
    files.list("list the item", "", recursive="false")
    first = files.list("first page", maxResults=1)
    if token := first.headers.get("x-ms-continuation"):
        files.list("next page", maxResults=1, continuation=token)
    files.call("delete a folder with files", "DELETE", "/Files/new")
    files.call("delete recursively", "DELETE", "/Files/new?recursive=true")
    files.call("read a deleted file", "GET", "/Files/new/x.txt")


def names(service: Service) -> None:
    files = Files(service, "Names")
    files.write("/Files/x", "x")
    workspace, lakehouse = service.workspace(), files.lakehouse
    found = service.call(None, "GET", f"/v1/workspaces/{workspace}").json["displayName"]
    name = urllib.parse.quote(found, safe="")
    for step, path in (
        ("by name", f"/{name}/{files.name}.Lakehouse/Files/x"),
        ("in capitals", f"/{name.upper() if '%' not in name else name}/{files.name.upper()}.LAKEHOUSE/Files/x"),
        ("file in capitals", f"/{workspace}/{lakehouse}/Files/X"),
        ("folder in capitals", f"/{workspace}/{lakehouse}/FILES/x"),
        ("workspace name and item ID", f"/{name}/{lakehouse}/Files/x"),
        ("workspace ID and item name", f"/{workspace}/{files.name}.Lakehouse/Files/x"),
        ("item ID with a type", f"/{workspace}/{lakehouse}.Lakehouse/Files/x"),
        ("item without a type", f"/{name}/{files.name}/Files/x"),
        ("missing item", f"/{workspace}/{uuid.uuid4()}/Files/x"),
        ("missing workspace", f"/{uuid.uuid4()}/{lakehouse}/Files/x"),
    ):
        service.call(step, "HEAD", path, api="onelake")
    service.call("workspace", "HEAD", f"/{workspace}?resource=filesystem", api="onelake")
    service.call("no token", "GET", f"/{workspace}/{lakehouse}/Files/x", api="onelake", token="")
    query = urllib.parse.urlencode({"resource": "filesystem", "recursive": "true", "directory": f"{files.name}.Lakehouse/Files"})
    listed = service.call(None, "GET", f"/{name}?{query}", api="onelake").json
    service.note("listed by name", [service.cleaner.text(entry["name"]) for entry in (listed or {}).get("paths", [])])


def writing(service: Service) -> None:
    files = Files(service, "Writing")
    file = "/Files/x"
    files.call(None, "PUT", f"{file}?resource=file")
    files.call("append with a gap", "PATCH", f"{file}?action=append&position=3", "def")
    files.call("flush with a gap", "PATCH", f"{file}?action=flush&position=6")
    files.call("append the start", "PATCH", f"{file}?action=append&position=0", "abc")
    files.call("flush within a piece", "PATCH", f"{file}?action=flush&position=5")
    files.call("flush all", "PATCH", f"{file}?action=flush&position=6")
    files.call("append below the length", "PATCH", f"{file}?action=append&position=2", "x")
    files.call("append without a position", "PATCH", f"{file}?action=append", "x")
    files.call("append and flush", "PATCH", f"{file}?action=append&position=6&flush=true", "g")
    files.call("append to a missing file", "PATCH", "/Files/none?action=append&position=0", "x")
    files.call("set access control", "PATCH", f"{file}?action=setAccessControl", x_ms_owner="nobody")
    files.call("create only if new", "PUT", f"{file}?resource=file", If_None_Match="*")
    files.call("wrong ETag", "PUT", f"{file}?resource=file", If_Match='"0x1"')
    files.call("folder in place of a file", "PUT", f"{file}?resource=directory")
    files.call("file below a file", "PUT", f"{file}/y?resource=file")
    files.call("file in place of a folder", "PUT", "/Files/folder/in?resource=file")
    files.call("file in place of a folder: result", "PUT", "/Files/folder?resource=file")
    files.call("read a folder", "GET", "/Files")


def renaming(service: Service) -> None:
    files, other = Files(service, "Renaming"), Files(service, "Target")
    for path in ("/Files/a/x", "/Files/b/y", "/Files/z"):
        files.write(path, "x")

    def rename(step: str, source: str, target: str, place: Files = files) -> None:
        place.call(step, "PUT", target, x_ms_rename_source=files.root + source)

    rename("missing source", "/Files/none", "/Files/n")
    rename("into itself", "/Files/a", "/Files/a/in")
    rename("onto itself", "/Files/a", "/Files/a")
    rename("onto a folder with files", "/Files/a", "/Files/b")
    rename("folder onto a file", "/Files/a", "/Files/z")
    rename("missing parent", "/Files/a", "/Files/no/a")
    rename("folder", "/Files/a", "/Files/c")
    rename("file onto a file", "/Files/c/x", "/Files/z")
    rename("into another lakehouse", "/Files/z", "/Files/z", other)
    files.list("what is left")


def managed(service: Service) -> None:
    files = Files(service, "Managed")
    for path in ("", "/Files", "/Tables", "/Other", "/Other/x"):
        files.call(f"create {path or 'the item'}", "PUT", f"{path}?resource=directory")
    for path in ("/Files", "/Tables"):
        files.call(f"delete {path}", "DELETE", f"{path}?recursive=true")
    files.call("create in Tables", "PUT", "/Tables/t?resource=directory")
    files.call("create a file in Tables", "PUT", "/Tables/f?resource=file")


CHECKS = [
    Check("onelake", "Write, read, list and delete files", basics, "items"),
    Check("onelake", "Names and IDs in OneLake addresses", names, "items"),
    Check("onelake", "Appending, flushing and conditions", writing, "items"),
    Check("onelake", "Renaming files and folders", renaming, "items"),
    Check("onelake", "Fixed folders of an item", managed, "items"),
]
