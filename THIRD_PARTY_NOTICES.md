# Third-party notices

textile contains no copied or ported third-party source code at present, only the data below. NuGet packages keep their own licences.

When code is copied or ported, record here: the project and URL, commit, licence, files affected and what was changed. Include the licence text and any required notices.

## Windows time zone names

`src/Textile/Fabric/WindowsTimeZones.txt` is part of textile's builds. It comes from [Unicode CLDR](https://github.com/unicode-org/cldr), release 48, `common/supplemental/windowsZones.xml`, reduced to one IANA zone per Windows name. It is under the Unicode License V3, included at the top of the file.

## Microsoft API specifications

Used by the tests only; not part of textile's builds. `specs/update.py` reduces them to the emulated calls and removes descriptions and examples.

| Files | Source | Commit | Licence |
|---|---|---|---|
| `specs/fabric.json` | [microsoft/fabric-rest-api-specs](https://github.com/microsoft/fabric-rest-api-specs) | `13c6764e0b2e213b8a3df5ce58b04bbff841aa56` | MIT, in [specs/fabric.LICENSE.txt](specs/fabric.LICENSE.txt) |
| `specs/powerbi.json` | [microsoft/PowerBI-CSharp](https://github.com/microsoft/PowerBI-CSharp) | `feb3439a39a0a96fddf389c5a80aac53082fec34` | MIT, in [specs/powerbi.LICENSE.txt](specs/powerbi.LICENSE.txt) |
