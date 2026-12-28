"""Decides which requests may be sent, so that a mistake in a check cannot touch anything it did not create."""

from __future__ import annotations

import json
import re
from typing import Any

# Addresses below a workspace that create an item. Others, such as roles, would change the workspace itself.
ITEM_COLLECTIONS = {"items", "dataPipelines", "dataflows", "environments", "lakehouses", "notebooks", "reports", "semanticModels"}
PLAIN_PATH = re.compile(r"/v1(/[A-Za-z0-9_-]+)+")


class Refused(Exception):
    """The request was not sent."""


class Guard:
    """Knows what one run created. `shared` is an existing workspace that the run may add its items to."""

    def __init__(self, run: str, shared: str | None = None, reserved: bool = False, jobs: bool = False) -> None:
        self.run = run
        self.shared = shared.lower() if shared else None
        self.reserved = reserved
        self.jobs = jobs
        self.workspaces: set[str] = set()
        self.items: set[str] = set()
        # IDs that existed before the run. They can never become "created by this run".
        self.existing: set[str] = {self.shared} if self.shared else set()
        # Set by Service.job, which waits for each job, so that only one runs at a time.
        self.starting_job = False

    def created(self, kind: str, value: str) -> None:
        if value.lower() in self.existing:
            raise Refused(f"the {kind} existed before this run")
        (self.workspaces if kind == "workspace" else self.items).add(value.lower())

    def is_our_name(self, name: Any) -> bool:
        """The name of the run, alone or followed by a space. Lakehouses only allow underscores in place of both."""
        forms = rf"{re.escape(self.run)}( |$)|{re.escape(self.run.replace('-', '_'))}(_|$)"
        return isinstance(name, str) and re.match(forms, name, re.IGNORECASE) is not None

    def check(self, method: str, path: str, body: Any, api: str) -> None:
        """Raises Refused unless the request only reads, or only concerns what this run created."""
        if method == "GET":
            return
        path = path.split("?")[0]
        if api != "fabric" or method not in ("POST", "PATCH", "PUT", "DELETE") or not PLAIN_PATH.fullmatch(path):
            raise Refused(f"{method} {path}: there is no rule that allows it")
        body = _parse(body)
        name = body.get("displayName") if isinstance(body, dict) else None
        if isinstance(name, str) and name and not self.is_our_name(name):
            raise Refused(f"{method} {path}: the name does not start with {self.run}")

        parts = path.split("/")[2:]
        if parts[0] != "workspaces":
            raise Refused(f"{method} {path}: only workspaces and their items may be changed")
        if len(parts) == 1:
            if method != "POST":
                raise Refused(f"{method} {path}: only creating a workspace is allowed")
            return

        workspace, rest = parts[1].lower(), parts[2:]
        if workspace == self.shared:
            self._check_shared(method, path, rest, name)
        elif workspace not in self.workspaces:
            raise Refused(f"{method} {path}: this run did not create the workspace")
        if "jobs" in rest and method != "DELETE" and rest[-1] != "cancel":
            if not self.jobs:
                raise Refused(f"{method} {path}: jobs need --jobs")
            if not self.starting_job:
                raise Refused(f"{method} {path}: jobs must be started with Service.job")

    def _check_shared(self, method: str, path: str, rest: list[str], name: Any) -> None:
        if not rest or rest[0] not in ITEM_COLLECTIONS:
            raise Refused(f"{method} {path}: an existing workspace must not be changed")
        if len(rest) == 1:
            if method != "POST" or not (self.reserved or self.is_our_name(name)):
                raise Refused(f"{method} {path}: only creating an item with a name of this run is allowed")
        elif rest[1].lower() not in self.items:
            raise Refused(f"{method} {path}: this run did not create the item")


def _parse(body: Any) -> Any:
    if not isinstance(body, str):
        return body
    try:
        return json.loads(body)
    except ValueError:
        return None
