# Bundled and downloadable companion definitions

Each subdirectory is one companion: a bounded UTF-8 `animations.xml`, plus optional historical gallery
artwork. Every one of them **is** published for download: the catalog builder lists each directory that
holds an `animations.xml`, so this file states no count that a new companion would make wrong.

`companions.json` is the runtime manifest, not a historical gallery index. It maps each directory to its
`folder`, `author` and `lastupdate`, and `packaging/New-ContentCatalog.ps1` **hard-fails** without it
rather than falling back to title-cased folder ids — that fallback once shipped a catalog in which every
companion was named after its folder and had no author. Every entry in `catalog.json`'s `companions`
array is generated from this directory plus that manifest, with a branch-pinned raw URL and a SHA-256
that the app verifies before install.

## Author and test a companion

Author a companion as one bounded UTF-8 `animations.xml` file with these elements.

- header metadata and a base64-encoded **48x48 ICO** tray icon;
- a base64-encoded PNG sprite sheet with equal-sized grid cells;
- bounded spawn, animation, transition, child, and optional MP3 sound definitions.

The current element-by-element format, limits, and worked authoring example are in
[`grimoire/03-companion-xml-format.md`](../grimoire/03-companion-xml-format.md). The upstream wiki and
online editor are useful historical references, but `Resources/animations.xsd` and the shared
`CompanionXmlValidator` define what this build actually accepts.

To test one, drag a local `animations.xml` onto a running companion, or start:

```powershell
.\DesktopAICompanion.exe localxml=path\to\animations.xml
```

Only bounded, reparse-free local XML files are accepted. Remote `webxml=` and legacy `install=`
arguments are recognised and refused. A rejected dropped file leaves the current companion unchanged.

In the gallery, **Use** looks for the selected pet in the configured library first. The configured library can be a local folder, a mapped drive or a UNC share. The pet's own directory and its `animations.xml` must be ordinary filesystem entries beneath that root. A missing library copy lets the gallery use the bundled copy. If the library copy cannot be read or decoded, the gallery shows the read error and keeps the current companion. If the XML is readable but fails validation or staging, the gallery reports that it could not apply the companion.

Startup, extra pets, module requests for pet XML, and tick settings in the Companions pane now read installed definitions only from ordinary files beneath the configured root, using valid UTF-8 (with or without a BOM) or BOM-marked UTF-16 or UTF-32 in either byte order. At startup, an unreadable installed definition can still run from its saved XML copy. If neither definition can run, the app starts the built-in eSheep and keeps the saved selection. Once the tray icon is ready, the app requests a Windows notification naming the fallback and its reason. The same reason is reported once while the selected pet continues to need a fallback. A launch that needs no fallback clears the notice history, including one that uses `localxml=` or runs a saved copy of XML you loaded by hand.

There is no separate validator executable. The previous instructions here built a `Tools\PetTester.sln`
against a `.\Pets\` directory; neither has existed since the rename, and validation now lives in the app
itself. To convert a Shimeji skin instead of authoring by hand, use `tools/ShimejiConvert`.

## A tick variant beside the classic file

A companion directory may also hold `tick/`: one document per member of a tick-runtime pack (breeding, opt-in window
actions, interactions) and `tick/variant.json`, `{ "minHostVersion": "..." }`, the first app version that may install
it. The catalog builder writes it under the entry's `tick` key and leaves `url`, `sha256` and `bytes` on the classic
`animations.xml`, which an app below the floor, or one released before the variant existed, installs as it always did.
Each member's pack id, member key and role come from the document's own header; its file name is only an address (a
safe id). `packaging/CompanionTickVariant.ps1` reads the layout for both the builder and
`packaging/Test-ContentCatalogIntegrity.ps1`; the design is under `bl/c` in `docs/DESIGN-REGISTER.md`.

## Contribution and rights requirements

A proposed directory should have a unique, filesystem-safe name and contain:

- `animations.xml`;
- a `README.md` with accurate authorship, source, and license information; and
- optionally, `icon.png` as gallery artwork (the runtime icon lives as ICO bytes inside
  `animations.xml`).

Add the companion to `companions.json` with its author, then regenerate `catalog.json` — that is what
makes it downloadable, so the manifest is deliberately the thing you update.

**Rights are not machine-checked any more.** The fail-closed `@downloadable-pet-art` record in
`packaging/source-rights-evidence.json` no longer exists; that gate was retired with the enterprise
release pipeline and has not been replaced. Sprite redistribution is listed as an open blocker in
[`THIRD_PARTY_NOTICES.md`](../THIRD_PARTY_NOTICES.md), which records what is known per asset and states
plainly that a complete grant is not held for every one. Before shipping a new companion, retain
source-specific evidence covering the exact bytes, authorship, license or permission, attribution
obligations, and redistribution scope. The depicted characters remain their owners' intellectual
property regardless of who drew the sprites.
