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

## Later

- [ ] Releases: publish the binaries and the container image, with the licences of bundled packages
- [ ] Capture sanitised responses from a dev workspace and resolve `assumed` behaviours
- [ ] XMLA over `powerbi://`, which also allows model names with punctuation, but needs HTTPS on port 443 with a trusted certificate
- [ ] XMLA beyond role members: tables, queries, creating roles
- [ ] TMDL and TMSL conversion
- [ ] Notebook `ipynb` and `fabricGitSource` conversion, ideally after the tenant capture
- [ ] Default definitions for items created without one
- [ ] Notebook-specific job URLs, job parameters and job schedules
- [ ] Power BI beyond `fabric-tools`: listing groups and datasets, My workspace addresses, enhanced refresh, `.xlsx` imports
- [ ] Simulated failures for XMLA, dropped connections and slow answers
- [ ] API coverage beyond `fabric-tools`

## Outside this repository

- [x] `fabric-tools`: one endpoint setting for Fabric, Power BI and XMLA, with a fake token
- [ ] `fabric-tools`: push the fixes, then set the variable `FABRIC_TOOLS_REF` of this repository to that commit, so CI runs the compatibility tests
- [x] `fabric-tools`: `dataflow deploy --publish` never returned
- [ ] `fabric-tools`: `paginated-report deploy` onto an existing report always fails, because the name taken from the file is rejected as `--name`. Then remove the expected failure in `tests/compat/test_powerbi.py`
- [ ] `fabric-tools`: `dataflow-gen1 deploy` from a remote origin fails without `--name`. Then remove the expected failure in the same file
