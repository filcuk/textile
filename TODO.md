# To do

## Milestone 1: fabric-tools coverage

- [x] Scaffold
- [x] Core: store, clock, auth, workspaces, items, paging, reset and seed
- [x] Definitions and long-running operations for the 9 Fabric kinds
- [x] Jobs, `applyChanges` and pipeline activity runs
- [x] XMLA feasibility test with Microsoft's client library; findings in [DESIGN.md](DESIGN.md#xmla-findings)
- [x] XMLA role members over plain HTTP
- [x] Power BI: groups, reports, export, imports, Gen1 dataflows, model refresh
- [x] Simulated failures and request log
- [x] Contract checks, CI, Windows/Linux/macOS builds, container image, public coverage table

## Milestone 2: everything that needs no tenant

In this order:

- [x] Compatibility tests with the .NET `fabric-tools`
- [ ] Default definitions for items created without one
- [ ] Notebook-specific job URLs, job parameters and job schedules
- [ ] Power BI beyond `fabric-tools`: listing groups and datasets, My workspace addresses, enhanced refresh, `.xlsx` imports
- [ ] Simulated failures for XMLA, dropped connections and slow answers
- [ ] Notebook `ipynb` and `fabricGitSource` conversion
- [ ] TMDL and TMSL conversion
- [ ] Releases: publish the binaries and the container image, with the licences of bundled packages. Test the container image first

## Milestone 3: checks against real Fabric

Only a free Fabric account is available, no Premium or paid capacity.

- [ ] Find out which `assumed` behaviours a free account can check
- [ ] Capture sanitised responses with an opt-in recorder, and resolve those behaviours
- [ ] List the ones that stay unconfirmed in [DESIGN.md](DESIGN.md)

## Later, when needed

- [ ] XMLA over `powerbi://`, which also allows model names with punctuation, but needs HTTPS on port 443 with a trusted certificate
- [ ] XMLA beyond role members: tables, queries, creating roles
- [ ] API coverage beyond `fabric-tools`

## Outside this repository

- [ ] `fabric-tools`: push the .NET version, then set the variable `FABRIC_TOOLS_REF` of this repository to that commit, so CI runs the compatibility tests
