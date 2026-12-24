from __future__ import annotations

import pytest
from fabric_tools.client import FabricApiError, FabricClient

DEV = "10000000-0000-4000-8000-000000000001"
NOTEBOOK = "20000000-0000-4000-8000-000000000001"


def test_lists_every_page_of_workspaces(fabric: FabricClient) -> None:
    names = [row["displayName"] for row in fabric.list_workspaces()]
    assert names == ["Demo Dev", "Demo Test", "My workspace"]


def test_reads_workspace_and_item(fabric: FabricClient) -> None:
    assert fabric.get_workspace(DEV)["capacityId"]
    assert fabric.get_item(DEV, NOTEBOOK)["type"] == "Notebook"


def test_lists_items_across_pages_and_by_type(fabric: FabricClient) -> None:
    assert len(fabric.list_items(DEV)) == 3
    assert [row["id"] for row in fabric.list_items(DEV, type="Notebook")] == [NOTEBOOK]


def test_typed_delete_then_not_found(fabric: FabricClient) -> None:
    fabric.request("DELETE", f"/workspaces/{DEV}/notebooks/{NOTEBOOK}")
    with pytest.raises(FabricApiError) as caught:
        fabric.get_item(DEV, NOTEBOOK)
    assert caught.value.status_code == 404
    assert caught.value.error_code == "ItemNotFound"
    assert caught.value.request_id
