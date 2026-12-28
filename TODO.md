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
- [x] Default definitions for items created without one
- [x] Notebook-specific job URLs, job parameters and job schedules
- [x] Power BI beyond `fabric-tools`: listing groups and datasets, My workspace addresses, enhanced refresh, `.xlsx` imports
- [x] Simulated failures for XMLA, dropped connections and slow answers
- [x] Notebook `ipynb` and `fabricGitSource` conversion
- [x] TMDL and TMSL conversion
- [x] Releases: publish the binaries and the container image, with the licences of bundled packages
- [x] First release: `v0.1.0`

## Next: more of the API

Each part comes with its checks against real Fabric.

- [x] Safe checks: a barrier around everything a run did not create, existing workspaces, dry run
- [x] Capacities and workspace roles
- [x] Folders
- [x] Lakehouse items
- [x] HTTPS, opt-in
- [x] OneLake files
- [x] Table listing
- [x] Git: built-in repository, connection and status
- [x] Git: commit and update
- [x] Deployment pipelines
- [ ] Release `v0.2.0`

## Milestone 3: checks against real Fabric

The checks are scripted in `tests/fabric/`, ready to run at any time; see [DEVELOPMENT.md](DEVELOPMENT.md#checks-against-real-fabric).

- [x] Script that asks real Fabric and textile the same questions, records cleaned answers and compares them
- [x] Workspaces, items, errors, paging
- [x] Capacities and workspace roles
- [x] Folders
- [x] Lakehouses
- [x] OneLake files
- [x] Lakehouse tables
- [x] Git calls without a connection
- [x] Deployment pipelines
- [ ] Definitions
- [ ] Jobs and schedules
- [ ] Power BI
- [ ] XMLA, with Microsoft's client library
- [ ] `fabric-tools`: deploy, compare, download, run and delete for each kind
- [ ] Run everything against real Fabric, in an existing workspace on a capacity. Power BI items also need a Pro licence

Still to script:

### Definitions

- [ ] Default definition of each kind created without one, and whether a dataflow's `name` follows a rename
- [ ] Notebook conversion in both directions, compared with textile: cell IDs, `kernelspec`, raw cells, other tags, attachments, SQL, Scala and R notebooks, and what a stored `ipynb` keeps
- [ ] Semantic model conversion in both directions, compared with textile: line breaks, order of files and properties, text with several lines in TMSL, function names with a dot, and the version in `definition.pbism`
- [ ] What the service rewrites: upload each kind, download it and compare
- [ ] The generated `.platform`: schema version, `description`, `logicalId`
- [ ] Whether the request or `.platform` wins for name, description and `logicalId` on create
- [ ] Invalid definitions: error code, and whether it comes at once or as a failed operation
- [ ] Format of a report when none is requested
- [ ] Whether `definition.pbir` accepts `byPath`, or a model that does not exist
- [ ] Whether deleting a semantic model deletes its reports, also in other workspaces
- [ ] Operations: `percentComplete`, result of an update, `Retry-After`, and all headers and the result address of a failed one

### Capacities and roles

- [ ] Role assignments of a second real account: which names the answers show, and whether a group's type is returned. Needs an account that agrees to it
- [ ] What an inactive capacity refuses
- [ ] Reading the workspaces with `roles` after the caller's own role changed

### Folders

- [ ] Importing a file into a folder through Power BI, and folders in My workspace
- [ ] How many folders a workspace can have

### Lakehouses

- [ ] Names that start with a digit or underscore, which the checks cannot create because every name starts with their own
- [ ] Files of other items in OneLake, and what listing a whole workspace shows

### Git

These need a real repository, and credentials for it.

- [ ] Connecting: errors for a missing repository, branch or folder, and for conflicting logical IDs
- [ ] `initializeConnection`: `workspaceHead` and `requiredAction` in each case, status before it and before the first update, and calling it again
- [ ] With `PreferRemote`, what happens to items that are only in the workspace
- [ ] Status: `SameChanges`, items deleted on both sides, moved items, namesakes on both sides, renamed directories, and `.platform` in the file details
- [ ] Directory names for items with special characters, and for two items that would get the same one
- [ ] Exact files of each kind: report connections, IDs inside pipelines and other definitions, and line breaks
- [ ] Commit: default message, unknown item IDs, a report without its model, and what the operation returns as result
- [ ] Update: errors for conflicts, missing `allowOverrideItems` and a wrong `remoteCommitHash`; whether additions need `allowOverrideItems`; which items stay changed when one fails
- [ ] Whether errors of commit and update come at once or as a failed operation
- [ ] Broken repositories: invalid `.platform`, repeated logical IDs, item directories inside others

### Deployment pipelines

- [ ] Pairing by folder when names repeat, and after a counterpart was deleted
- [ ] Reports bound to a model of another pipeline, and model roles with members
- [ ] Deploying to another region, over an inactive capacity, and while another deployment runs
- [ ] Which steps a failed deployment shows, and what of it stays in the target
- [ ] Which types are ignored, and which item IDs inside definitions are replaced

### Jobs

- [ ] Job type names reported for apply changes and the `execute` addresses, and whether they ignore case
- [ ] Which kinds skip a second run as `Deduped`
- [ ] Cancelling: timing, and cancelling a finished job
- [ ] Order and length of job lists, and the code for an unknown job
- [ ] Refreshing a dataflow that was never published
- [ ] Activity runs: required time filters, activities that never ran, nested activities, and a failed run
- [ ] A pipeline with circular or unknown dependencies
- [ ] Which kinds accept `parameters`, and the errors for invalid ones
- [ ] Notebook kernel names for each engine, and calls without `beta`
- [ ] Schedules: limit per item, code for an unknown one, invalid values, and which `jobType` names are accepted
- [ ] Schedules: whether a past start also runs a job after an update, how `Cron` counts, and times skipped by clock changes

### Power BI

- [ ] Codes and statuses: duplicate or missing import name, invalid file, unknown group, report or dataset
- [ ] What My workspace returns through the group addresses
- [ ] Whether an invalid upload fails at once or as a failed import
- [ ] Import result of a Gen1 dataflow, and the name generated on a conflict
- [ ] Whether `partitions` in an uploaded `model.json` are refused
- [ ] `.pbix`: how a live connection names its model, whether overwriting keeps the IDs, and exporting a live connection with `IncludeModel`
- [ ] Whether Fabric lists Gen1 dataflows, or Power BI lists Gen2 ones
- [ ] Groups: which filters work, whether they ignore case, and the errors for invalid changes
- [ ] Datasets: which fields are returned, also for a model with roles
- [ ] Whether addresses without a group also find items in other workspaces
- [ ] What uploading an `.xlsx` creates, and whether dataflows can be imported into My workspace
- [ ] Enhanced refresh (needs a capacity): status while running and when cancelled, attempts, and errors for invalid options
- [ ] Refresh: a second one while the first is running, and `serviceExceptionJson` of a failed one

### XMLA

- [ ] Whether redeploying a model keeps role members, and whether downloading it includes them
- [ ] Which member types are accepted, and what a duplicate member returns
- [ ] Form and texts of errors: unknown model, role or member

## Later, when needed

- [ ] XMLA over `powerbi://`, which also allows model names with punctuation, but needs HTTPS on port 443 with a trusted certificate
- [ ] XMLA beyond role members: tables, queries, creating roles
- [ ] The `sqlEndpoints` addresses
- [ ] The Blob API of OneLake, which `deltalake` and similar tools use, and leases
- [ ] Consider loading files into lakehouse tables
- [ ] Git: committing single files, item options and deployment plans for updates, and workspace relations
- [ ] Git `connectionSettings`, which is in preview, and item directories with the old `item.metadata.json`
- [ ] Consider replacing item IDs inside definitions in Git and when deploying, as Fabric does
- [ ] Deployment plans and options for single items; deploying paginated reports and `.pbix` files; pipelines in seeds
- [ ] Consider a real local Git repository in place of the built-in one, so that `git clone` and `push` work

## Outside this repository

- [ ] `fabric-tools`: push the .NET version, then set the variable `FABRIC_TOOLS_REF` of this repository to that commit, so CI runs the compatibility tests
