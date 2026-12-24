# Structure

```
src/Textile/
  Program.cs       CLI entry point
  TextileApp.cs    Builds the server; used by the CLI and by tests
  Core/            Shared behaviour: errors, JSON types
tests/
  Textile.Tests/   In-process API tests
```

Planned, created when first needed:

```
src/Textile/
  Kinds.cs         Table of item types, URL collections, required parts and job types
  Fabric/          Workspaces, items, definitions, operations, jobs
  PowerBi/         Groups, reports, imports, dataflows, refreshes
  Xmla/            Semantic model roles, after a feasibility test
  Control/         /_textile/ test controls
specs/             Pinned, trimmed Microsoft API specs with their licences
tests/compat/      The Python fabric-tools, run against textile over HTTP
```
