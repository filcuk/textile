"""Git integration without a connection. Nothing here reaches a real repository: every request is refused before that."""

from __future__ import annotations

from client import Check, Service


def errors(service: Service, workspace: str) -> None:
    git = f"/v1/workspaces/{workspace}/git"
    service.call("connection", "GET", f"{git}/connection")
    service.call("credentials", "GET", f"{git}/myGitCredentials")
    service.call("status", "GET", f"{git}/status")
    service.call("change credentials", "PATCH", f"{git}/myGitCredentials", {"source": "None"})
    service.call("initialize", "POST", f"{git}/initializeConnection", {})
    service.call("commit", "POST", f"{git}/commitToGit", {"mode": "All"})
    service.call("update", "POST", f"{git}/updateFromGit", {"remoteCommitHash": "0" * 40})
    service.call("disconnect", "POST", f"{git}/disconnect")
    service.call("connect without details", "POST", f"{git}/connect", {})
    # Without credentials, GitHub cannot be asked for the repository.
    details = {
        "gitProviderType": "GitHub", "ownerName": service.run, "repositoryName": service.run, "branchName": "main", "directoryName": "",
    }  # fmt: skip
    service.call("connect to GitHub without credentials", "POST", f"{git}/connect", {"gitProviderDetails": details})
    automatic = {"gitProviderDetails": details, "myGitCredentials": {"source": "Automatic"}}
    service.call("connect to GitHub with automatic credentials", "POST", f"{git}/connect", automatic)


def without_capacity(service: Service) -> None:
    errors(service, service.call(None, "POST", "/v1/workspaces", {"displayName": service.name("No capacity for Git")}).id)


CHECKS = [
    Check("git", "Git calls without a connection", lambda service: errors(service, service.own_workspace()), "capacity"),
    Check("git", "Git calls without a capacity", without_capacity),
]
