"""Manage semantic model role members, which fabric-tools does over XMLA."""

from __future__ import annotations

DEV = "10000000-0000-4000-8000-000000000001"
MEMBER = "ada@example.com"


def test_role_members(model: str, cli) -> None:
    target = ("-t", f"{DEV}:{model}")
    role = (*target, "--role", "Readers", "--member", MEMBER, "-s")
    listed = cli("semantic-model", "role", "list", *target)
    assert "Readers" in listed
    assert MEMBER not in listed

    cli("semantic-model", "role", "member", "add", *role)
    assert MEMBER in cli("semantic-model", "role", "list", *target)
    cli("semantic-model", "role", "member", "remove", *role)
    assert MEMBER not in cli("semantic-model", "role", "list", *target)


def test_unknown_role(model: str, cli) -> None:
    arguments = ("-t", f"{DEV}:{model}", "--role", "Writers", "--member", MEMBER, "-s")
    assert "Writers" in cli("semantic-model", "role", "member", "add", *arguments, expect=2)
