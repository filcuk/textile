# To do

## Milestone 1: fabric-tools coverage

- [x] Scaffold
- [x] Core: store, clock, auth, workspaces, items, paging, reset and seed
- [x] Definitions and long-running operations for the 9 Fabric kinds
- [x] Jobs, `applyChanges` and pipeline activity runs
- [x] XMLA feasibility test with Microsoft's client library; findings in [DESIGN.md](DESIGN.md#xmla-findings)
- [x] XMLA role members over plain HTTP
- [ ] Power BI: groups, reports, export, imports, Gen1 dataflows, model refresh
- [ ] Simulated failures and request log
- [ ] Contract checks, CI, Windows/Linux/macOS builds, container image, public coverage table

## Later

- [ ] Capture sanitised responses from a dev workspace and resolve `assumed` behaviours
- [ ] XMLA over `powerbi://`, which also allows model names with punctuation, but needs HTTPS on port 443 with a trusted certificate
- [ ] XMLA beyond role members: tables, queries, creating roles
- [ ] TMDL and TMSL conversion
- [ ] Notebook `ipynb` and `fabricGitSource` conversion, ideally after the tenant capture
- [ ] Default definitions for items created without one
- [ ] Notebook-specific job URLs, job parameters and job schedules
- [ ] API coverage beyond `fabric-tools`

## Outside this repository

- [ ] `fabric-tools`: one endpoint setting for Fabric, Power BI and XMLA, with a fake token
- [ ] `fabric-tools`: `dataflow deploy --publish` waits for `Succeeded`, but the published job status is `Completed`, so it never returns. Then remove the expected failure in `tests/compat/test_jobs.py`
