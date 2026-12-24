# To do

## Milestone 1: fabric-tools coverage

- [x] Scaffold
- [x] Core: store, clock, auth, workspaces, items, paging, reset and seed
- [x] Definitions and long-running operations for the 9 Fabric kinds
- [x] Jobs, `applyChanges` and pipeline activity runs
- [ ] XMLA feasibility test with Microsoft's client library
- [ ] Power BI: groups, reports, export, imports, Gen1 dataflows, model refresh
- [ ] Simulated failures and request log
- [ ] Contract checks, CI, Windows/Linux/macOS builds, container image, public coverage table

## Later

- [ ] Capture sanitised responses from a dev workspace and resolve `assumed` behaviours
- [ ] Remaining XMLA work, depending on the feasibility test
- [ ] TMDL and TMSL conversion
- [ ] Notebook `ipynb` and `fabricGitSource` conversion, ideally after the tenant capture
- [ ] Default definitions for items created without one
- [ ] Notebook-specific job URLs, job parameters and job schedules
- [ ] API coverage beyond `fabric-tools`

## Outside this repository

- [ ] `fabric-tools`: configurable base URLs and a development token
- [ ] `fabric-tools`: `dataflow deploy --publish` waits for `Succeeded`, but the published job status is `Completed`, so it never returns. Then remove the expected failure in `tests/compat/test_jobs.py`
