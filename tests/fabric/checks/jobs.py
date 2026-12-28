"""Jobs. These use the capacity, so they only run with --jobs."""

from __future__ import annotations

from client import Check, Service


def run_notebook(service: Service) -> None:
    notebook = service.item(None, "Notebook", "Job").id
    service.job("run", notebook, "RunNotebook")


CHECKS = [
    Check("jobs", "Run an empty notebook", run_notebook, "items", jobs=True),
]
