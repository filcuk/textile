# Structure

```
src/Textile/
  Program.cs       CLI entry point
  TextileApp.cs    Builds the server; used by the CLI and by tests
  Kinds.cs         Table of emulated item kinds and their URL collections
  Core/            Store, clock, tokens, paging, errors, JSON types
  Fabric/          Fabric API: workspaces, items, definitions, operations, jobs
  PowerBi/         Power BI API: groups, reports, imports, Gen1 dataflows, refreshes
  Xmla/            Semantic model role members over XMLA
  Control/         /_textile/ test controls: seeding, faults, request log
  Seeds/           Built-in demo seed
tests/
  Textile.Tests/   API tests, in process except for XMLA
  compat/          The Python fabric-tools, run against textile over HTTP
```

Planned, created when first needed:

```
specs/             Pinned, trimmed Microsoft API specs with their licences
```
