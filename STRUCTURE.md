# Structure

```
src/Textile/
  Program.cs       CLI entry point
  TextileApp.cs    Builds the server; used by the CLI and by tests
  Kinds.cs         Table of emulated item kinds and their URL collections
  Core/            Store, clock, tokens, paging, errors, JSON types
  Fabric/          Fabric API: workspaces, items, definitions, operations, jobs, schedules, Git, deployment pipelines
  OneLake/         Files of lakehouses, through the Data Lake storage API
  Models/          Semantic model conversion between TMDL and TMSL
  PowerBi/         Power BI API: groups, datasets, reports, imports, Gen1 dataflows, refreshes
  Xmla/            Semantic model role members over XMLA
  Control/         /_textile/ test controls: seeding, Git repositories, faults, request log
  Seeds/           Built-in demo seed
  Licenses/        Licence texts that builds include
tests/
  Textile.Tests/   API tests, in process except for XMLA, HTTPS and the Data Lake library
  compat/          The real fabric-tools program, run against textile (Windows only)
  fabric/          Checks against real Fabric, and its recorded answers
  smoke.py         Quick check of a published build or container
specs/
  update.py        Downloads and trims Microsoft's API specifications
  *.json           The result, used by the API tests; each has its licence beside it
COVERAGE.md        Every emulated address; kept in step by a test
Dockerfile         Container image
.github/workflows/ CI and releases
```
