# Design

These are the agreed decisions. Most are not implemented yet; see [TODO.md](TODO.md).

- **One store behind both APIs.** A report deployed through Fabric also appears in the Power BI list.
- **HTTP is the public interface.** Everything, including the test controls under `/_textile/`, must be usable from any language.
- **Fail loudly.** A route or method textile does not support returns `501` with `TextileNotEmulated`, in the Fabric error shape. Known limits return explicit errors.
- **Local only.** The server binds to loopback. HTTPS will be opt-in with a development certificate, and is needed for XMLA.
- **Fake sign-in.** Any non-empty bearer token is accepted; a missing one returns `401`. Tokens are never logged or stored.
- **Controllable time.** Long-running operations and jobs follow a test clock, and finish instantly by default.
- **Nothing really executes.** Notebook, pipeline, dataflow and refresh runs are simulated.
- **SQLite storage.** In memory by default, or in a file when requested.

## Fidelity

Each emulated behaviour is labelled with its evidence:

| Label | Meaning |
|---|---|
| `spec` | Microsoft's published API specification |
| `docs` | Microsoft's documentation |
| `reference` | Observed in another emulator |
| `assumed` | Best guess, to be checked |
| `recorded` | Captured from a real tenant |

`assumed` behaviours form the checklist for the later tenant capture.

## Known limits

- A `.pbix` cannot be generated from a report folder, or unpacked into one.
- TMDL and TMSL model formats are not converted into each other.
