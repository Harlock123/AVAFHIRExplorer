# AGENTS.md

Notes for anyone, human or AI agent, changing this code. `README.md` covers what the program does; this file covers
how the code is put together and the rules that keep it working.

## What this is

An explorer for FHIR R4 in C# on .NET 10 and Avalonia 11.3, the FHIR sibling of AVA HL7 Explorer
(`~/RiderProjects/AVAHL7Explorer`), from which its agent, chat and hosting code came. It reads JSON, XML and NDJSON
files and, read-only, FHIR servers; shows a resource as a tree with its R4 definitions beside its JSON; follows
references; runs FHIR searches and FHIRPath over the open files; validates against the R4 definitions, invariants
included; draws a patient's chart with trend graphs and a reference graph; converts, merges and splits; and writes
de-identified copies. It has an AI Chat (F12) and an MCP server (in the open window with `--mcp --attach`, headless
with `--mcp`, over the network with `--http`, port 8781), whose tools only read, except for writing new files in the
working folder and selecting things in the window. Agents see de-identified values unless the person allows otherwise.

## Commands

```bash
dotnet build AVAFHIRExplorer.slnx
dotnet test AVAFHIRExplorer.slnx
dotnet run --project src/AVAFHIRExplorer [files] [--real | --deidentify]
dotnet run --project src/AVAFHIRExplorer -- --mcp --root FOLDER [--real] [--server URL]   # the MCP server on stdio
dotnet run --project src/AVAFHIRExplorer -- --mcp --attach                               # a bridge to the open window
dotnet run --project src/AVAFHIRExplorer -- --mcp --http 8781 --root FOLDER              # over the network, with a token
dotnet run --project src/AVAFHIRExplorer -- --deidentify INPUT OUTPUT                     # de-identified copies
dotnet run --project src/AVAFHIRExplorer -- install-desktop                              # Linux: the app launcher entry (uninstall-desktop)
FHIR_SHOTS=/tmp/shots dotnet test --filter Screenshots                                   # the README's pictures, headless
FHIR_LIVE_SERVER=http://localhost:11434 FHIR_LIVE_MODEL=qwen3:1.7b dotnet test --filter LiveModelTests
python3 tools/make_definitions.py FOLDER   # FOLDER: HL7's R4 definitions.json.zip, unzipped (hl7.org/fhir/R4)
python3 tools/make_samples.py              # rewrites the made-up samples
```

`dotnet test | head` stalls: write the output to a file and grep it.

## Layout

- `Directory.Build.props`: net10.0, nullable on, for everything. `src/AVAFHIRExplorer.Core` also has warnings as errors.
- `src/AVAFHIRExplorer.Core/`: no Avalonia code.
  - `Definitions/R4.cs` and `r4.json.gz` (embedded): the R4 types (`TypeDef`, its `ElementDef`s by path, `Rules`),
    required value sets, search parameters. Element rows are `[path, min, max, types, short, binding, rules?]`;
    references are written `Reference(Patient|Group)`, content references `@Path`. `R4.Child(Position, name)` walks
    into an element, resolving choice names (`valueQuantity` is `value[x]` as `Quantity`) and data types. Rebuild
    the file with `tools/make_definitions.py`, never by hand.
  - `Fhir/FhirDocument.cs`: a Bundle's entries, one resource, or NDJSON (read as a collection); `Find` by number,
    `Type/id` or type; `Resolve`; `Text` and `Spans` (the indented JSON and each element's place in it, which the
    JSON view highlights; spans are keyed by the element's path). `FhirXml.cs`: XML both ways, guided by the
    definitions. `Bundles.cs`: making Bundles (PUT/POST requests for transactions) and NDJSON.
  - `FhirFile.cs` (a file or server result, read through a de-identifier or not; `Format` is the format it is written
    in, `ServerNext` a server page's real next link) and `FhirLibrary.cs` (several open, `Resolve` across them).
  - `FhirPath/`: `FhirPathParser` (lexer and precedence parser to an AST) and `FhirPathEngine` (`Node` carries the
    JSON, its type from the definitions and its path; `Compile` caches).
  - `Search.cs`: `FhirQuery.Parse`, then each parameter's FHIRPath expression from the definitions, matched by type.
  - `Validation.cs`: `Validator.Check` walks each resource against the definitions and runs the invariants;
    `Formats` holds the primitive types' patterns.
  - `Chart.cs` (patients, sections, series), `References.cs`, `Tree.cs` (`FhirTree`: what the window, `get_resource`
    and the exports show), `Export.cs`, `Deidentifier.cs` and `DeidentifyCommand.cs`, `Server/FhirClient.cs` (GET
    only, its own host only).
- `src/AVAFHIRExplorer.Mcp/`: the MCP server, no Avalonia.
  - `FhirTools.cs` (reading, the server, the view), `FhirTools.Writing.cs` (new files), `FhirTools.Orchestration.cs`
    (batch, steps files, checkpoints). Handlers read files off the UI thread and touch the window only through
    `IExplorerHost.RunAsync`. `Read` and `Write` wrap every handler: they pick the lens (the session's `Deidentifier`,
    or none when the person allows real values), add `"deidentified"` to every answer, and turn exceptions into MCP
    tool errors.
  - `Hosting.cs`: `ViewState` (files, file, resource number, element path within the resource), `ViewPicture`,
    `IExplorerSession` (with `Server`, the connected `FhirClient`), `ExplorerHost`, `HeadlessSession`.
  - `Workspace.cs`, `ExplorerServer.cs` (instructions, argument checks, recording), `Recipes.cs` (6),
    `LiveListener`, `LiveBridge`, `NetworkListener`, `McpCommandLine`, `Json`: shared with the other AVA apps, names
    changed; fix them together.
- `src/AVAFHIRExplorer/`: the window, built in code with no XAML.
  - `MainWindow.cs` (sources list, Resource tab, menus, following references, `CurrentView`/`ShowView` for agents),
    `MainWindow.Pages.cs` (Chart, References, FHIRPath, Search, Problems, Server), `MainWindow.Commands.cs` (files
    written, each through `PickSaveFile`/`PickFolder`, which tests answer), `MainWindow.Agents.cs`.
  - `Graphs.cs`: `TrendChart` and `ReferenceGraph`, drawn in `Render`. `RawText.cs`: the JSON view's runs and
    `ViewPainter` (agents' pictures). `Look.cs`: colours.
  - `Agents/`: the chat (`Chat/`, `ChatPanel.cs`, AVA HL7 Explorer's with this app's wording), `LiveAgents.cs`,
    `AgentMain.cs`, `AgentSettings.cs`.
- `tests/AVAFHIRExplorer.Tests/`: `CoreTests` (definitions, reading, XML, Bundles, FHIRPath, search, validation, chart,
  references, exports, and `FakeServer`, an in-process FHIR server the other tests use too), `DeidentifierTests`,
  `WindowTests` (and `LiveAgentTests`, `Screenshots`), `Agents/AgentTests` (every tool, the no-leak test, every recipe,
  the chat on `FakeModelServer` and `FakeMessagesServer`), `Agents/LiveModelTests` (opt-in).
- `samples/` (made by `tools/make_samples.py`), `Screenshots/` (the README's pictures).

## Rules that keep it working

- **Core stays free of Avalonia.** Reading, definitions, FHIRPath, search, validation, de-identification and the
  client belong in `AVAFHIRExplorer.Core`, where tests check them without a window.
- **The definitions decide.** Element names, types, cardinality, bindings and search expressions come from `R4`;
  don't hard-code a resource's shape. A behaviour that needs a type's structure should walk it with `R4.Child`.
- **Resources count from 1, and so does everything an agent sees.** Paths within a resource are written
  `name[0].family`; tree nodes' paths are `Type/id:name[0].family`, but `ViewState.Path` (what agents see) is the
  part after the colon, so no id leaks through it.
- **The window shows real values; agents see what the lens gives them.** Every tool reads files through `Load`, and
  the server through the client with the lens. A new tool that reads another way would bypass de-identification:
  don't. De-identified ids are stand-ins, so recipes and tests never pass a sample's real id to a tool: they use
  numbers, types, or ids an earlier answer gave.
- **The no-leak test is the contract.** `AgentTests.No_tool_result_carries_…` calls every tool on every sample (and
  the fake server) and fails if any answer, or any file an agent wrote, contains a real name, identifier, id, address,
  phone number or date from the samples. A new tool goes into that test; a new place for people's details goes into
  `Deidentifier` (and the test's `Phi()`), with a sample that has one.
- **De-identifying keeps the data working.** Same structure, codes and results; stand-in ids are valid ids and every
  reference and `fullUrl` moves with them, so the copy still resolves and validates. One key per session keeps
  stand-ins consistent; never save the key.
- **Servers are read, never written.** `FhirClient` sends GET only, and only to its own base address.
- **Agents never write over or delete.** Paths go through `Workspace`; only new files, or files this session wrote.
- **New tools** need `[Description]` on the tool and every parameter (snake_case), the right `ReadOnly` and
  `OpenWorld` annotations, a place in `AgentTests.ToolNames`, a test, and a line in the README's tool table. Recipes
  are run call by call by `AgentTests`; their default files are the samples'.
- **No real model, keys, servers or user settings in tests.** `SettingsIsolation` points `AgentSettings.FolderOverride`
  at a temporary folder; chat tests answer from the fake model servers; server tests use `CoreTests.FakeServer`.
- **Don't name a Window method `Show()`**: it hides `Window.Show` and breaks the headless tests.
- **The icon** is drawn in `src/AVAFHIRExplorer/Assets/Icon/AppIcon.svg` (and `AppIcon-small.svg` for 16 to 24 px);
  run `Assets/Icon/make-icons.sh` after changing either and commit the `.ico`, `.png` and `.icns` it writes. Every
  window gets the icon from a style in `App.cs`, so new windows (and dialogs made with `new Window`) need nothing. The
  macOS builds are made on a `macos-15` runner: `build.yml` puts the program in `AVAFHIRExplorer.app/Contents/MacOS`
  with `AppIcon.icns` and `packaging/macos/Info.plist` (`__VERSION__` filled in from `Directory.Build.props`), seals
  the bundle with an ad hoc `codesign`, and starts the arm64 one with `--version`. CI checks every Windows `.exe`
  embeds the icon (`tools/check_exe_icon.py`) and every program is one self-extracting file
  (`tools/check_single_file.py`); keep both. `--version`/`-v` prints `AVAFHIRExplorer <version>` with no window. Tagged
  releases start their notes with `packaging/release-install.md`; each build job attaches its own file to the release
  (no Actions artifacts: the account's artifact storage is full). On Linux,
  `AVAFHIRExplorer install-desktop` (`DesktopEntry.cs`, run by `Program` before anything else) writes a desktop entry
  whose `StartupWMClass` is the window's X11 class, the assembly name `AVAFHIRExplorer`.
- **No real files in the repository.** Samples use invented patients, identifiers and addresses.

## Making a change

- Run `dotnet test` after any change (it takes under a minute).
- After a layout change, run with `FHIR_SHOTS` and look at the pictures; refresh `Screenshots/` when they change.
- Pushes to `main` publish builds to the rolling `latest` pre-release; a `v*` tag makes a proper release.
