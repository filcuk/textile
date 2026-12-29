"""Compares cleaned answers with a recording."""

from __future__ import annotations

from typing import Any

MISSING = "(missing)"
# Texts of errors are textile's own; only their presence counts.
TEXTS = {"message", "moreDetails"}


def flatten(value: Any, path: str = "") -> dict[str, Any]:
    if isinstance(value, dict) and value:
        return {key: entry for name, part in value.items() for key, entry in flatten(part, f"{path}.{name}".lstrip(".")).items()}
    if isinstance(value, list) and value:
        return {key: entry for i, part in enumerate(value) for key, entry in flatten(part, f"{path}[{i}]").items()}
    return {path: "<text>" if path.rsplit(".", 1)[-1] in TEXTS and value else value}


def differences(recorded: Any, actual: Any) -> list[tuple[str, Any, Any]]:
    left, right = flatten(recorded), flatten(actual)
    return [
        (path or "value", left.get(path, MISSING), right.get(path, MISSING))
        for path in sorted({**left, **right})
        if left.get(path, MISSING) != right.get(path, MISSING)
    ]


def compare(recording: dict[str, Any], checks: list[Any]) -> tuple[list[str], int, int]:
    """Returns a report in Markdown, the number of unexplained differences, and of steps compared."""
    lines: list[str] = []
    unexplained = compared = 0
    for check in checks:
        recorded = recording.get(check.title)
        if recorded is None:
            continue
        rows: list[str] = []
        for step in dict.fromkeys([*recorded["steps"], *check.steps]):
            compared += 1
            found = differences(recorded["steps"].get(step, MISSING), check.steps.get(step, MISSING))
            known = check.known.get(step)
            if found and not known:
                unexplained += len(found)
            note = f" Known: {known}" if known else ""
            rows += [f"| {step} | `{path}` | `{left}` | `{right}` |{note} |" for path, left, right in found]
        if rows:
            lines += [f"### {check.title}", "", "| Step | Field | Fabric | textile | |", "|---|---|---|---|---|", *rows, ""]
    return lines, unexplained, compared
