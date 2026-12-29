"""Removes private data from answers. Text is only kept when it is known to be harmless."""

from __future__ import annotations

import base64
import json
import re
from typing import Any

# Text of these properties is chosen by the service or by our own checks. All other text becomes "<text>".
SAFE = {
    "activityType", "artifactType", "capacityAssignmentProgress", "code", "configuredBy", "contentProviderType",
    "createdReport", "currentRefreshType", "datasetMode", "defaultSchema", "encoding", "endpoint", "errorCode", "extendedStatus",
    "failureType", "format", "gitConnectionState", "importState", "importantNotice", "invokeType", "itemType", "jobType", "language",
    "message", "moreDetails", "path", "payloadType", "preDeploymentDiffState", "provisioningStatus", "refreshType", "reportType", "resourceType", "role", "sensitivity",
    "state", "status", "targetStorageMode", "type", "weekdays", "times",
}  # fmt: skip
TOKENS = {"continuationToken", "continuationUri", "embedToken"}
HOSTS = {"api.fabric.microsoft.com", "api.powerbi.com", "app.fabric.microsoft.com", "app.powerbi.com", "127.0.0.1"}
HEADERS = {
    "accept-ranges", "content-range", "content-type", "deployment-id", "location", "retry-after", "x-ms-acl", "x-ms-error-code", "x-ms-group",
    "x-ms-operation-id", "x-ms-owner", "x-ms-permissions", "x-ms-properties", "x-ms-public-api-error-code", "x-ms-rejected-headers",
    "x-ms-resource-type",
}  # fmt: skip
NO_ID = "00000000-0000-0000-0000-000000000000"

GUID = re.compile(r"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}")
JWT = re.compile(r"\beyJ[\w-]*\.[\w-]*\.?[\w-]*")
EMAIL = re.compile(r"[^\s\"'<>@]+@[^\s\"'<>@]+\.[^\s\"'<>@]+")
TIME = re.compile(r"\d{4}-\d\d-\d\d[T ]\d\d:\d\d(:\d\d)?(\.\d+)?")
URL = re.compile(r"(https?)://([^/\s\"'<>:]+)(:\d+)?")
LONG = re.compile(r"[A-Za-z0-9+/=_-]{40,}")
PLACEHOLDER = re.compile(r"<[a-z][a-z .0-9-]*>")


class Cleaner:
    def __init__(self, run: str) -> None:
        self.run = run
        # Names of lakehouses have underscores instead.
        self._run = re.compile("[-_]".join(map(re.escape, run.split("-"))), re.IGNORECASE)
        self.ids: dict[str, str] = {}
        # An existing workspace, whose other items must not be recorded, and its name.
        self.shared: str | None = None
        self.shared_name: str | None = None
        self.secrets: list[str] = []

    def name_id(self, value: str, label: str) -> None:
        """Shows this ID as a label, so that recordings tell which object is meant."""
        self.ids.setdefault(value.lower(), f"<{label}>")

    def hide_token(self, token: str) -> None:
        """Remembers what the token says about its user and tenant, to find it in other text."""
        self.secrets.append(token)
        try:
            body = token.split(".")[1]
            claims = json.loads(base64.urlsafe_b64decode(body + "=" * (-len(body) % 4)))
        except (IndexError, ValueError):
            return
        for key in ("name", "given_name", "family_name", "upn", "unique_name", "preferred_username", "email", "ipaddr", "tid"):
            value = claims.get(key)
            if isinstance(value, str) and len(value) > 2:
                self.secrets.append(value)
                if "@" in value:
                    self.secrets.append(value.split("@")[1])
        self.secrets.sort(key=len, reverse=True)

    def text(self, value: str) -> str:
        for secret in self.secrets:
            value = re.sub(re.escape(secret), "<private>", value, flags=re.IGNORECASE)
        value = JWT.sub("<token>", value)
        value = EMAIL.sub("<email>", value)
        value = GUID.sub(lambda found: self._id(found[0]), value)
        value = self._run.sub("<run>", value)
        # Keeps the notation of a time, which matters, but not the time.
        value = TIME.sub(lambda found: re.sub(r"\d", "0", found[0]), value)
        value = URL.sub(self._url, value)
        return LONG.sub("<long>", value)

    def _id(self, value: str) -> str:
        return value if value == NO_ID else self.ids.get(value.lower(), "<id>")

    def _url(self, found: re.Match[str]) -> str:
        host = found[2].lower()
        if host == "127.0.0.1" or host in HOSTS:
            return "<api>" if host in ("127.0.0.1", "api.fabric.microsoft.com", "api.powerbi.com") else f"https://{host}"
        return "<api>" if host.endswith(".analysis.windows.net") else "https://<host>"

    def value(self, value: Any, key: str = "") -> Any:
        if isinstance(value, dict):
            # Property names may be data too, for example when they are IDs.
            return {self.text(name): self.value(entry, name) for name, entry in value.items()}
        if isinstance(value, list):
            return [self.value(entry, key) for entry in value if key != "value" or self.is_ours(entry)]
        if not isinstance(value, str):
            return value
        if key in TOKENS:
            return "<token>"
        if key == "errorCode" and re.fullmatch(r"[A-Za-z]{1,80}", value):
            # Some are so long that they look like a secret.
            return value
        if self.shared_name and key in ("message", "moreDetails"):
            value = re.sub(re.escape(self.shared_name), "<private>", value, flags=re.IGNORECASE)
        text = self.text(value)
        harmless = key in SAFE or not re.search(r"[^\W_]", PLACEHOLDER.sub("", text)) or "<run>" in text
        return text if harmless or re.fullmatch(r"[0:.TZ +-]+", text) else "<text>"

    def is_ours(self, entry: Any) -> bool:
        """Lists also contain other objects of the account. Those are left out completely."""
        if not isinstance(entry, dict):
            return True
        text = json.dumps(entry).lower()
        if str(entry.get("id")).lower() == self.shared:
            return True
        return self._run.search(text) is not None or any(known in text for known in self.ids if known != self.shared)

    def headers(self, headers: dict[str, str]) -> dict[str, str]:
        return {name: self.text(value) for name, value in sorted(headers.items()) if name in HEADERS}
