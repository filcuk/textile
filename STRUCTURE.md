# Structure

```
src/Textile/
  Program.cs       CLI entry point
  TextileApp.cs    Builds the server; used by the CLI and by tests
  Kinds.cs         Table of emulated item kinds and their URL collections
  Core/            Store, clock, tokens, paging, errors, JSON types
  Fabric/          Fabric API: workspaces, items, definitions, operations
  Control/         /_textile/ test controls and seeding
  Seeds/           Built-in demo seed
tests/
  Textile.Tests/   In-process API tests
  compat/          The Python fabric-tools, run against textile over HTTP
```

Planned, created when first needed:

```
src/Textile/
  Fabric/          Also jobs
  PowerBi/         Groups, reports, imports, dataflows, refreshes
  Xmla/            Semantic model roles, after a feasibility test
specs/             Pinned, trimmed Microsoft API specs with their licences
```
