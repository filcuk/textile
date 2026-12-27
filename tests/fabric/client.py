"""Calls the API and records its cleaned answers."""

from __future__ import annotations

import base64
import json
import os
import shutil
import subprocess
import time
import urllib.error
import urllib.request
import uuid
from collections.abc import Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from clean import Cleaner

RESOURCES = {"fabric": "https://api.fabric.microsoft.com", "powerbi": "https://analysis.windows.net/powerbi/api"}
ROOTS = {"fabric": "https://api.fabric.microsoft.com", "powerbi": "https://api.powerbi.com"}
MAX_WAIT = 900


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
    """What makes up one check in a recording."""

    group: str
    title: str
    run: Callable[["Service"], None]
    needs: str = "nothing"
    slow: bool = False
    steps: dict[str, Any] = field(default_factory=dict)
    known: dict[str, str] = field(default_factory=dict)
    problem: str | None = None


class Service:
    """Real Fabric, or a running textile."""

    def __init__(self, url: str | None, capacity: str | None, created: Path) -> None:
        self.url = url
        self.capacity = capacity
        self.run = f"textile-check-{uuid.uuid4().hex[:8]}"
        self.cleaner = Cleaner(self.run)
        self.current: Check | None = None
        self._created = created
        self._tokens: dict[str, tuple[str, float]] = {}
        self._opener = urllib.request.build_opener(_NoRedirect)
        self._workspace: str | None = None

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
    ) -> Answer:
        """Sends a request and records the answer as a step, unless `step` is None.

        `body` is JSON, or text to send as it is. `token` replaces the real one; an empty one sends none.
        `known` explains why textile differs on purpose.
        """
        answer = self._send(method, path, body, api, token)
        if method == "POST" and path == "/v1/workspaces" and answer.status == 201:
            self._remember(answer.id)
            self.cleaner.name_id(answer.id, "workspace")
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

    def _send(self, method: str, path: str, body: Any, api: str, token: str | None) -> Answer:
        data = body.encode() if isinstance(body, str) else None if body is None else json.dumps(body).encode()
        for attempt in range(6):
            request = urllib.request.Request((self.url or ROOTS[api]) + path, data, method=method)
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
            state = self._send("GET", f"/v1/operations/{operation}", None, "fabric", None)
            if not isinstance(state.json, dict) or state.json.get("status") in ("Succeeded", "Failed"):
                break
            if time.monotonic() > end:
                raise CannotContinue("an operation did not finish")
            time.sleep(1 if self.url else min(int(state.headers.get("retry-after", "5")), 30))
        self.call(step and f"{step}: operation", "GET", f"/v1/operations/{operation}")
        return self.call(step and f"{step}: result", "GET", f"/v1/operations/{operation}/result")

    def workspace(self) -> str:
        """The workspace that all checks of a run share."""
        if self._workspace is None:
            body = {"displayName": self.run, **({"capacityId": self.capacity} if self.capacity else {})}
            self._workspace = self.call(None, "POST", "/v1/workspaces", body).id
        return self._workspace

    def item(self, step: str | None, kind: str, name: str, parts: dict[str, Any] | None = None, format: str | None = None) -> Answer:
        """Creates an item, waits for it, and returns the answer that has its ID, or the error."""
        body: dict[str, Any] = {"displayName": f"{self.run} {name}", "type": kind}
        if parts:
            body["definition"] = definition(parts, format)
        answer = self.finish(step, self.call(step, "POST", f"/v1/workspaces/{self.workspace()}/items", body))
        if isinstance(answer.json, dict) and answer.json.get("id"):
            self.cleaner.name_id(answer.json["id"], f"{kind.lower()} {len(self.cleaner.ids)}")
        return answer

    # Cleaning up

    def _remember(self, workspace: str) -> None:
        if not self.url:
            self._created.parent.mkdir(parents=True, exist_ok=True)
            with self._created.open("a", encoding="utf-8") as file:
                file.write(workspace + "\n")

    def delete_created(self) -> int:
        """Deletes the workspaces that this script created, also those of earlier runs. Returns how many are left."""
        if self.url or not self._created.exists():
            return 0
        left = []
        for workspace in self._created.read_text(encoding="utf-8").split():
            answer = self._send("DELETE", f"/v1/workspaces/{workspace}", None, "fabric", None)
            if answer.status not in (200, 404):
                left.append(workspace)
        self._created.write_text("".join(f"{workspace}\n" for workspace in left), encoding="utf-8")
        return len(left)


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
        raise SystemExit("Install the Azure CLI and run 'az login', or set FABRIC_TOKEN and POWERBI_TOKEN.")
    command = [program, "account", "get-access-token", "--resource", resource, "--query", "accessToken", "--output", "tsv"]
    result = subprocess.run(command, capture_output=True, text=True)
    if result.returncode:
        raise SystemExit("The Azure CLI has no token. Run 'az login --allow-no-subscriptions' first.")
    return result.stdout.strip()
