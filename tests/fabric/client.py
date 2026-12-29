"""Calls the API and records its cleaned answers."""

from __future__ import annotations

import base64
import json
import os
import shutil
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from collections.abc import Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from clean import Cleaner
from guard import PIPELINE, Guard

RESOURCES = {
    "fabric": "https://api.fabric.microsoft.com",
    "powerbi": "https://analysis.windows.net/powerbi/api",
    "onelake": "https://storage.azure.com",
}
ROOTS = {
    "fabric": "https://api.fabric.microsoft.com",
    "powerbi": "https://api.powerbi.com",
    "onelake": "https://onelake.dfs.fabric.microsoft.com",
}
MAX_WAIT = 900
JOB_ENDS = {"Completed", "Failed", "Cancelled", "Deduped"}


class CannotContinue(Exception):
    """A check needs something that the service did not provide."""


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    # A redirect would send the token to another host.
    def redirect_request(self, *_: Any) -> None:
        return None


@dataclass
class Answer:
    status: int
    headers: dict[str, str]
    content: bytes

    @property
    def json(self) -> Any:
        try:
            return json.loads(self.content)
        except ValueError:
            return None

    @property
    def id(self) -> str:
        value = self.json.get("id") if isinstance(self.json, dict) else None
        if not (200 <= self.status < 300 and value):
            raise CannotContinue(f"got status {self.status} instead of a new object")
        return value


@dataclass
class Check:
    """What makes up one check in a recording.

    `needs` is "nothing" (it may create ordinary workspaces), "items" (a workspace on a capacity, which may hold other
    items), "whole workspace" (one on a capacity that is there only for the checks) or "capacity" (one that new
    workspaces can be assigned to). `jobs` marks checks that run jobs.
    """

    group: str
    title: str
    run: Callable[["Service"], None]
    needs: str = "nothing"
    slow: bool = False
    jobs: bool = False
    steps: dict[str, Any] = field(default_factory=dict)
    known: dict[str, str] = field(default_factory=dict)
    problem: str | None = None


class Service:
    """Real Fabric, or a running textile."""

    def __init__(
        self,
        url: str | None,
        capacity: str | None = None,
        *,
        shared: str | None = None,
        reserved: bool = False,
        jobs: bool = False,
        created: Path | None = None,
        show: Callable[[str], None] | None = None,
    ) -> None:
        """`created` is the file that lists what to delete later, and `show` is told about every change."""
        self.url = url
        self.capacity = capacity
        self.run = f"textile-check-{uuid.uuid4().hex[:8]}"
        self.guard = Guard(self.run, shared, reserved, jobs)
        self.cleaner = Cleaner(self.run)
        self.current: Check | None = None
        self._created = created
        self._show = show
        self._creating: set[str] = set()
        self._tokens: dict[str, tuple[str, float]] = {}
        self._opener = urllib.request.build_opener(_NoRedirect)
        self._workspace: str | None = None
        if shared:
            self.cleaner.name_id(shared, "workspace")
            self.cleaner.shared = shared.lower()

    # Calls

    def call(
        self,
        step: str | None,
        method: str,
        path: str,
        body: Any = None,
        *,
        api: str = "fabric",
        token: str | None = None,
        known: str | None = None,
        headers: dict[str, str] | None = None,
    ) -> Answer:
        """Sends a request and records the answer as a step, unless `step` is None.

        `body` is JSON, or text to send as it is. `token` replaces the real one; an empty one sends none.
        `known` explains why textile differs on purpose.
        """
        answer = self._send(method, path, body, api, token, headers)
        if step:
            recorded: dict[str, Any] = {"status": answer.status, "headers": self.cleaner.headers(answer.headers)}
            if answer.content:
                value = answer.json
                recorded["body"] = "<not json>" if value is None else self.cleaner.value(value)
            self.note(step, recorded, known)
        return answer

    def note(self, step: str, value: Any, known: str | None = None) -> None:
        """Records a finding that is not an answer itself, such as a count."""
        assert self.current is not None and step not in self.current.steps, step
        self.current.steps[step] = value
        if known:
            self.current.known[step] = known

    def _send(
        self, method: str, path: str, body: Any = None, api: str = "fabric", token: str | None = None, headers: dict[str, str] | None = None
    ) -> Answer:
        """Every request goes through here, and so through the guard."""
        self.guard.check(method, path, body, api, headers)
        if self._show and method not in ("GET", "HEAD"):
            name = body.get("displayName") if isinstance(body, dict) else None
            self._show(f"{method} {path}{f' ({name[:60]})' if isinstance(name, str) and name else ''}")
        if method == "POST":
            self._remember("run", shared=self.guard.shared)
            if path == "/v1/deploymentPipelines":
                self._remember("pipelines")
        answer = self._request(method, path, body, api, token, headers)
        if api != "onelake":
            self._track(method, path, answer)
        return answer

    def _request(self, method: str, path: str, body: Any, api: str, token: str | None, headers: dict[str, str] | None = None) -> Answer:
        data = body.encode() if isinstance(body, str) else None if body is None else json.dumps(body).encode()
        for attempt in range(6):
            root = ROOTS[api] if not self.url else f"{self.url}/onelake" if api == "onelake" else self.url
            request = urllib.request.Request(root + path, data, headers or {}, method=method)
            if api == "onelake":
                request.add_header("x-ms-version", "2023-08-03")
            request.add_header("Accept", "application/json")
            if data is not None:
                request.add_header("Content-Type", "application/json")
            elif method in ("POST", "PATCH", "PUT"):
                request.add_header("Content-Length", "0")
            if value := self.token(api) if token is None else token:
                request.add_header("Authorization", f"Bearer {value}")
            try:
                with self._opener.open(request, timeout=120) as response:
                    answer = Answer(response.status, _headers(response), response.read())
            except urllib.error.HTTPError as error:
                answer = Answer(error.code, _headers(error), error.read())
            if answer.status != 429 or attempt == 5:
                return answer
            time.sleep(min(int(answer.headers.get("retry-after", "30")), 120))
        raise AssertionError

    def token(self, api: str) -> str:
        if self.url:
            return "fake"
        value, expires = self._tokens.get(api, ("", 0.0))
        if time.monotonic() > expires:
            value = os.environ.get(f"{api.upper()}_TOKEN", "") or _token_from_azure_cli(RESOURCES[api])
            self._tokens[api] = value, time.monotonic() + 600
            self.cleaner.hide_token(value)
        return value

    # Building blocks for checks

    def finish(self, step: str | None, answer: Answer) -> Answer:
        """Waits for a long-running operation. Records its last state and its result."""
        operation = answer.headers.get("x-ms-operation-id")
        if answer.status != 202 or not operation:
            return answer
        end = time.monotonic() + MAX_WAIT
        while True:
            state = self._send("GET", f"/v1/operations/{operation}")
            if not isinstance(state.json, dict) or state.json.get("status") in ("Succeeded", "Failed"):
                break
            if time.monotonic() > end:
                raise CannotContinue("an operation did not finish")
            time.sleep(1 if self.url else min(int(state.headers.get("retry-after", "5")), 30))
        self.call(step and f"{step}: operation", "GET", f"/v1/operations/{operation}")
        return self.call(step and f"{step}: result", "GET", f"/v1/operations/{operation}/result")

    def job(self, step: str, item: str, kind: str, body: Any = None) -> None:
        """Runs a job on an item, waits for it, and cancels it if it takes too long or the run is interrupted."""
        jobs = f"/v1/workspaces/{self.workspace()}/items/{item}/jobs"
        self.guard.starting_job = True
        try:
            answer = self.call(step, "POST", f"{jobs}/{kind}/instances", body)
        finally:
            self.guard.starting_job = False
        if answer.status != 202:
            return
        instance = urllib.parse.urlsplit(answer.headers.get("location", "")).path.rsplit("/", 1)[-1]
        self.cleaner.name_id(instance, "job")
        end = time.monotonic() + MAX_WAIT
        finished = False
        try:
            while time.monotonic() < end:
                state = self._send("GET", f"{jobs}/instances/{instance}").json
                if isinstance(state, dict) and state.get("status") in JOB_ENDS:
                    finished = True
                    break
                time.sleep(0.2 if self.url else 10)
        finally:
            if not finished:
                self._send("POST", f"{jobs}/instances/{instance}/cancel")
        if not finished:
            raise CannotContinue("a job took too long and was cancelled")
        self.call(f"{step}: end", "GET", f"{jobs}/instances/{instance}")

    def workspace(self) -> str:
        """The workspace for items: the existing one that was given, or our own."""
        return self.guard.shared or self.own_workspace()

    def own_workspace(self) -> str:
        """A new workspace that all checks of a run share. It has a capacity only if one was given."""
        if self._workspace is None:
            body = {"displayName": self.run, **({"capacityId": self.capacity} if self.capacity else {})}
            self._workspace = self.call(None, "POST", "/v1/workspaces", body).id
        return self._workspace

    def wait_for_capacity(self, workspace: str) -> None:
        """Waits until a workspace is assigned to its capacity, or the assignment has failed."""
        end = time.monotonic() + 120
        while time.monotonic() < end:
            state = self._send("GET", f"/v1/workspaces/{workspace}").json
            if isinstance(state, dict) and state.get("capacityAssignmentProgress") in ("Completed", "Failed"):
                return
            time.sleep(0.2 if self.url else 5)
        raise CannotContinue("the workspace was not assigned in time")

    def read_all(self, path: str) -> list[dict[str, Any]]:
        """Reads all pages of a list."""
        found: list[dict[str, Any]] = []
        token = None
        while True:
            page = self._send("GET", path + (f"?continuationToken={urllib.parse.quote(token, safe='')}" if token else ""))
            if page.status != 200 or not isinstance(page.json, dict):
                raise CannotContinue(f"got status {page.status} instead of a list")
            found += page.json.get("value", [])
            token = page.json.get("continuationToken")
            if not token:
                return found

    def name(self, name: str, kind: str = "") -> str:
        """The name of a new object, which starts with the run. Lakehouses do not allow hyphens or spaces."""
        return f"{self.run} {name}".replace("-", "_").replace(" ", "_") if kind == "Lakehouse" else f"{self.run} {name}"

    def item(
        self, step: str | None, kind: str, name: str, parts: dict[str, Any] | None = None, format: str | None = None, workspace: str | None = None
    ) -> Answer:
        """Creates an item, waits for it, and returns the answer that has its ID, or the error."""
        body: dict[str, Any] = {"displayName": self.name(name, kind), "type": kind}
        if parts:
            body["definition"] = definition(parts, format)
        answer = self.finish(step, self.call(step, "POST", f"/v1/workspaces/{workspace or self.workspace()}/items", body))
        if isinstance(answer.json, dict) and answer.json.get("id"):
            self.cleaner.name_id(answer.json["id"], f"{kind.lower()} {len(self.cleaner.ids)}")
        return answer

    # Keeping track, and cleaning up

    def _track(self, method: str, path: str, answer: Answer) -> None:
        """Notes what a request created, before anything else can go wrong."""
        parts = path.split("?")[0].split("/")[2:]
        if method == "GET":
            if len(parts) == 4 and parts[0] == "deploymentPipelines" and parts[2] == "stages":
                self._track_deployed(parts[1], answer)
                return
            # The result of creating an item that took longer.
            if len(parts) != 3 or parts[0] != "operations" or parts[2] != "result" or parts[1] not in self._creating:
                return
            kind = "item"
        elif method == "POST" and len(parts) == 1:
            kind = PIPELINE if parts[0] == "deploymentPipelines" else "workspace"
        elif method == "POST" and len(parts) == 3 and parts[1].lower() == self.guard.shared:
            kind = "item"
            if answer.status == 202 and (operation := answer.headers.get("x-ms-operation-id")):
                self._creating.add(operation)
        else:
            return
        value = answer.json.get("id") if isinstance(answer.json, dict) and 200 <= answer.status < 300 else None
        if value:
            self._keep(kind, value)

    def _track_deployed(self, pipeline: str, answer: Answer) -> None:
        """A deployment can create a workspace. Its ID only appears in the stage, together with the name we chose."""
        stage = answer.json if isinstance(answer.json, dict) and answer.status == 200 else {}
        value = stage.get("workspaceId")
        if value and pipeline.lower() in self.guard.pipelines and value.lower() not in self.guard.workspaces:
            if stage.get("workspaceName") in self.guard.deployed_names:
                self._keep("workspace", value)

    def _keep(self, kind: str, value: str) -> None:
        self.guard.created(kind, value)
        self._write({"run": self.run, "kind": kind, "id": value})
        if kind != "item":
            self.cleaner.name_id(value, kind)

    def _remember(self, kind: str, **more: Any) -> None:
        # Written before the first change, so that clean-up can look for objects whose ID never arrived.
        if self._created and not any(entry["run"] == self.run and entry["kind"] == kind for entry in self._entries()):
            self._write({"run": self.run, "kind": kind, **more})

    def _write(self, entry: dict[str, Any]) -> None:
        if self._created:
            self._created.parent.mkdir(parents=True, exist_ok=True)
            with self._created.open("a", encoding="utf-8") as file:
                file.write(json.dumps(entry) + "\n")

    def _entries(self) -> list[dict[str, Any]]:
        if not self._created or not self._created.exists():
            return []
        return [json.loads(line) for line in self._created.read_text(encoding="utf-8").splitlines() if line]

    def clean_up(self) -> list[str]:
        """Deletes what this script created, also in earlier runs. Returns a description of everything that is left."""
        entries = self._entries()
        if not entries or not self._created:
            return []
        own, left, keep = self.guard, [], []
        try:
            for run in dict.fromkeys(entry["run"] for entry in entries):
                mine = [entry for entry in entries if entry["run"] == run]
                try:
                    problems = self._clean_up_run(run, mine)
                except (CannotContinue, OSError) as error:
                    problems = [f"{run}: could not be cleaned up ({error})"]
                if problems:
                    left += problems
                    keep += mine
        finally:
            self.guard = own
        self._created.write_text("".join(json.dumps(entry) + "\n" for entry in keep), encoding="utf-8")
        return left

    def _clean_up_run(self, run: str, entries: list[dict[str, Any]]) -> list[str]:
        shared = next((entry["shared"] for entry in entries if entry["kind"] == "run"), None)
        self.guard = guard = Guard(run, shared)
        objects = [entry for entry in entries if "id" in entry]
        for entry in objects:
            guard.created(entry["kind"], entry["id"])
        problems, handled = [], set()
        # The newest first, because reports depend on models. Pipelines come before all, because they hold on to workspaces.
        for entry in sorted(reversed(objects), key=lambda entry: entry["kind"] != PIPELINE):
            kind, value = entry["kind"], entry["id"]
            path = {"workspace": f"/v1/workspaces/{value}", PIPELINE: f"/v1/deploymentPipelines/{value}"}.get(
                kind, f"/v1/workspaces/{shared}/items/{value}"
            )
            handled.add(value.lower())
            found = self._send("GET", path)
            if found.status == 404:
                continue
            name = found.json.get("displayName") if found.status == 200 and isinstance(found.json, dict) else None
            if found.status == 200 and not guard.is_our_name(name):
                problems.append(f"{kind} {value} is now named {name!r}, so it was not deleted")
                continue
            status = self._send("DELETE", path).status if found.status == 200 else found.status
            if status not in (200, 204, 404):
                problems.append(f"{kind} {value} could not be deleted (status {status})")
        # Without its ID nothing proves that an object is ours, so it is only reported.
        places = {"workspace": "/v1/workspaces"}
        if shared:
            places["item"] = f"/v1/workspaces/{shared}/items"
        if any(entry["kind"] == "pipelines" for entry in entries):
            places[PIPELINE] = "/v1/deploymentPipelines"
        for kind, path in places.items():
            for entry in self._unhandled(path, handled):
                problems.append(f"{kind} {entry['id']} named {entry['displayName']!r} was not deleted, because its creation was not confirmed")
        return problems

    def _unhandled(self, path: str, handled: set[str]) -> list[dict[str, Any]]:
        """Finds objects with a name of the run that were not deleted. SQL endpoints get a minute to follow their lakehouse."""
        end = time.monotonic() + 60
        while True:
            found = [
                entry for entry in self.read_all(path)
                if self.guard.is_our_name(entry.get("displayName")) and entry["id"].lower() not in handled
            ]  # fmt: skip
            if time.monotonic() > end or not any(entry.get("type") == "SQLEndpoint" for entry in found):
                return found
            time.sleep(0.2 if self.url else 5)


def definition(parts: dict[str, Any], format: str | None = None) -> dict[str, Any]:
    """Builds a definition from the content of each part: text, or JSON."""
    encoded = [
        {
            "path": path,
            "payload": base64.b64encode((text if isinstance(text, str) else json.dumps(text)).encode()).decode(),
            "payloadType": "InlineBase64",
        }
        for path, text in parts.items()
    ]
    return {**({"format": format} if format else {}), "parts": encoded}


def _headers(response: Any) -> dict[str, str]:
    return {name.lower(): value for name, value in response.headers.items()}


def _token_from_azure_cli(resource: str) -> str:
    program = shutil.which("az")
    if not program:
        raise SystemExit("Install the Azure CLI and run 'az login', or set FABRIC_TOKEN, POWERBI_TOKEN and ONELAKE_TOKEN.")
    command = [program, "account", "get-access-token", "--resource", resource, "--query", "accessToken", "--output", "tsv"]
    result = subprocess.run(command, capture_output=True, text=True)
    if result.returncode:
        raise SystemExit("The Azure CLI has no token. Run 'az login --allow-no-subscriptions' first.")
    return result.stdout.strip()
