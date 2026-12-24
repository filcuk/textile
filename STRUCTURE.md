# Structure

```
src/Textile/
  Program.cs       CLI entry point
  TextileApp.cs    Builds the server; used by the CLI and by tests
  Kinds.cs         Table of emulated item kinds and their URL collections
  Core/            Store, clock, tokens, paging, errors, JSON types
  Fabric/          Fabric API: workspaces, items, definitions, operations, jobs
  Xmla/            Semantic model role members over XMLA
  Control/         /_textile/ test controls and seeding
  Seeds/           Built-in demo seed
tests/
  Textile.Tests/   API tests, in process except for XMLA
  compat/          The Python fabric-tools, run against textile over HTTP
```

Planned, created when first needed:

```
src/Textile/
  PowerBi/         Groups, reports, imports, dataflows, refreshes
specs/             Pinned, trimmed Microsoft API specs with their licences
```
