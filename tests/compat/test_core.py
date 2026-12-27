"""List and inspect workspaces and items through the fabric-tools program."""

from __future__ import annotations

DEV = "10000000-0000-4000-8000-000000000001"
NOTEBOOK = "20000000-0000-4000-8000-000000000001"


def test_lists_every_page(cli) -> None:
    workspaces = cli("inspect", "workspace", "list")
    assert all(name in workspaces for name in ("Demo Dev", "Demo Test", "My workspace"))
    items = cli("inspect", "item", "list", "-t", DEV)
    assert all(name in items for name in ("Load Sales", "Nightly", "Bronze"))


def test_reads_workspace_and_item(cli) -> None:
    assert "Development workspace" in cli("inspect", "workspace", "get", "-t", DEV)
    assert "Load Sales" in cli("inspect", "item", "get", "-t", f"{DEV}:{NOTEBOOK}")


def test_deleted_item_is_not_found(cli) -> None:
    cli("notebook", "delete", "-t", f"{DEV}:{NOTEBOOK}", "-s")
    assert "ItemNotFound" in cli("inspect", "item", "get", "-t", f"{DEV}:{NOTEBOOK}", expect=2)
