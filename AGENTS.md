# AGENTS.md

Guidance for AI agents working on textile.

## Goal

A local, stateful emulator of the Fabric and Power BI REST APIs. The first milestone is every call made by `fabric-tools`. That tool is a .NET program, but textile must work for any HTTP client.

Read [DESIGN.md](DESIGN.md) before changing behaviour, [STRUCTURE.md](STRUCTURE.md) for the layout and [DEVELOPMENT.md](DEVELOPMENT.md) for commands.

## Rules

- Work one plan step at a time. Then stop, give a commit message and wait for "continue".
- Never commit unless asked. Use Conventional Commits.
- When the user asks for something to be done later, add it to [TODO.md](TODO.md).
- Never fake success for something that is not emulated.
- Never log or store bearer tokens. Never commit tenant data, tokens or real IDs.
- Do not change the `fabric-tools` repository from here.
- Record any code copied or ported from another project in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md), with its licence.
- Keep the code Native AOT-compatible: list every serialized type in `TextileJsonContext`, and do not use reflection-based JSON.
- Run the tests and the format check before finishing a step. Warnings are errors.
- When adding or removing a route, update [COVERAGE.md](COVERAGE.md) and, if Microsoft describes it, `specs/update.py`.
- When adding an `assumed` behaviour to [DESIGN.md](DESIGN.md), add a check for it to `tests/fabric/checks/` in the same step. If it cannot be scripted yet, list it in [TODO.md](TODO.md).
- Recordings in `tests/fabric/recordings/` only come from real Fabric. Never write or edit them by hand.
- Checks may only change what they created. Never loosen `tests/fabric/guard.py` for anything else. Never run the checks against real Fabric unless asked.
- Update the docs in the same step as the behaviour they describe.
