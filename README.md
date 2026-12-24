# AVA FHIR Explorer

A desktop explorer for **FHIR R4**: files (a Bundle or a single resource, JSON or XML, and bulk-data **NDJSON**) and,
read-only, **FHIR servers**. Open a file and every resource in it is listed; pick one and see it as a tree of elements,
each with its R4 definition beside it, next to its JSON with the selected element highlighted. Follow references from
resource to resource, search the open files with FHIR's own search parameters, ask questions in **FHIRPath**, validate
against the R4 definitions (invariants included), read a patient's whole chart with their results as **trend graphs**,
convert between JSON, XML and NDJSON, merge and split Bundles, and write de-identified copies to share.

It is the FHIR sibling of [AVA HL7 Explorer](https://github.com/Harlock123/AVAHL7Explorer) (HL7 v2 messages) and
[X12 Explorer](https://github.com/Harlock123/X12_820Explorer) (HIPAA claims and eligibility), and works the same way:
it only reads, and it de-identifies what AI agents see.

It has an **AI Chat** (F12) and an **MCP server**, so Claude or a model running on your own computer can answer "tell
me this patient's story", "why doesn't this Bundle validate?" or "how has their HbA1c moved?" with the same
definitions, search and FHIRPath the window uses. Agents get de-identified values unless you allow otherwise. See
[AI: the chat and agents](#ai-the-chat-and-agents).

![The Resource tab: an Observation's tree with each element's R4 type and cardinality, references followed to the patient and encounter, and the JSON with the selected value highlighted](Screenshots/main-window.png)

## Download

Builds for Windows, macOS and Linux (Intel/AMD and ARM) are on the
[latest release](https://github.com/Harlock123/AVAFHIRExplorer/releases/tag/latest); nothing else needs installing.
Unzip or untar, then:

- **Windows:** run `AVAFHIRExplorer.exe`.
- **macOS:** open `AVAFHIRExplorer.app` (drag it to Applications if you like). It isn't signed with an Apple
  developer ID, so the first time macOS won't open it: choose **Done**, then in **System Settings › Privacy &
  Security** scroll down to the note about AVAFHIRExplorer and click **Open Anyway**. If macOS says instead that the
  app "is damaged", it isn't: run `xattr -dr com.apple.quarantine AVAFHIRExplorer.app` once in Terminal, in the
  folder it is in. The program itself, for `--mcp` and the other
  command lines below, is `AVAFHIRExplorer.app/Contents/MacOS/AVAFHIRExplorer`.
- **Linux:** run `./AVAFHIRExplorer`. To put it in the app launcher (Omarchy's included) with its icon, and have file
  managers offer it for FHIR files (JSON, XML and NDJSON), run `./AVAFHIRExplorer install-desktop` once; again if you
  move it, and `./AVAFHIRExplorer uninstall-desktop` takes it out. It writes
  `~/.local/share/applications/avafhirexplorer.desktop` and the icon, and needs no root.

`AVAFHIRExplorer --version` (or `-v`) prints the name and version and opens no window.

## What it reads

| Kind | What | How it's recognised |
|---|---|---|
| FHIR R4 JSON | A Bundle (searchset, collection, transaction, batch, document…) or one resource | JSON with a `resourceType` |
| FHIR R4 XML | The same in FHIR's XML form, read through the definitions (arrays, typed primitives, `_element` extensions, XHTML narrative) | XML in the `http://hl7.org/fhir` namespace |
| NDJSON | Bulk-data export: one resource a line, any number of lines | One JSON resource on each line |
| A FHIR server | Searches, reads, histories and `$everything`, page by page (GET only) | The Server tab, or `--server` for agents |

Files are recognised by what's in them, not their extension. Everything is checked against the **official FHIR R4
(4.0.1) definitions**, built in: 146 resource types and the data types, 7,466 elements with their cardinality, types,
reference targets and bindings, 220 required value sets with their codes' meanings, 1,706 search parameters with their
FHIRPath expressions, and the specification's invariants (`pat-1`, `obs-6`, `per-1`…). They are compiled from HL7's
published `definitions.json` (CC0) by `tools/make_definitions.py`.

## The window

- **Files, server results and resources** (left): each open file or server result (in purple), and under it its
  resources (number, `Type/id` and a caption: a patient's name, a test and its value, a condition). Open with
  File › Open (Ctrl+O), by dropping files on the window, or on the command line: `AVAFHIRExplorer everything.json`.
- **Resource**: the resource as a tree. Beside each element: its value, its R4 type and cardinality, or what a code
  means; a reference shows the resource it leads to among everything open (in blue). Selecting an element highlights
  it in the JSON on the right and shows its full definition below. **Double-click a reference** (or View › Follow
  Reference, Ctrl+F) to go to what it points at; **Alt+←** comes back.
- **Chart**: one patient from every open file: demographics, then problems, allergies, medications, immunizations,
  encounters, procedures and reports, each with its date and status; and every numeric result as a **trend graph**
  (the reference range shaded, out-of-range values in orange, the latest value above). Click a point, or double-click
  a row, to open that resource.
- **References**: the selected resource in the middle, what refers to it on the left and what it refers to on the
  right, each arrow labelled with the element holding the reference. Click a box to walk on; double-click to open it.
  Below: every reference among the open files that leads nowhere.
- **FHIRPath**: an expression evaluated over this resource, this file or everything open. `resolve()` follows
  references across files; `%resource`, `today()`, `iif()` and `memberOf()` (the R4 value sets) all work.
  Double-click a result to see it in its resource.
- **Search**: FHIR search syntax, run over the open files (see below). Under the box, the typed resource type's search
  parameters.
- **Problems**: validation of this file or every open file. Double-click a problem to see where it is.
- **Server**: connect (no sign-in, a bearer token, or user and password), send requests, follow **Next Page**, and
  **Patient $everything** for the selected patient. What comes back opens on the left like a file.

![The Chart tab: a patient's demographics, problems, medications and visits beside trend graphs of weight, heart rate, glucose and HbA1c, with reference ranges shaded](Screenshots/chart.png)

### Search

Searches are written as a FHIR server takes them, with R4's own parameters (their FHIRPath expressions come from the
definitions), and run over the open files:

```
Observation?code=http://loinc.org|4548-4&date=ge2026-01-01&_sort=-date
Patient?family=brightwater&birthdate=lt1970
Condition?clinical-status=active&subject.name=brightwater              (chained)
Encounter?patient=Patient/pat-771030&_revinclude=Observation:encounter
Observation?value-quantity=gt7|http://unitsofmeasure.org|%
MedicationRequest?status:not=active
Brightwater                                                             (words, anywhere)
```

Token (`system|code`, `:text`, `:not`), string (`:exact`, `:contains`), date with every prefix (`eq ne lt gt le ge sa
eb ap`) and partial dates as ranges, reference (`Type/id`, chained, `:identifier`, a type modifier), quantity, number
and uri parameters, `:missing`, `_id`, `_lastUpdated`, `_include`, `_revinclude`, `_sort` and `_count`. Composite
parameters only a server can run are refused with a reason; parameters for servers (`_summary`, `_elements`) are noted
and ignored.

![The Search tab: HbA1c results since January, newest first, with their encounters included](Screenshots/search.png)

### FHIRPath

The engine covers what FHIR's own search parameters and invariants use: paths with choice types
(`value.ofType(Quantity)`) and primitive extensions; `where select exists all empty count distinct first last tail
skip take single`; `ofType is as`; `iif`; `union combine intersect exclude`; string functions (`contains startsWith
matches replace substring length upper lower join split`…); conversions (`toString toInteger toDecimal toBoolean
toDate` and their `convertsTo…`); maths; dates and quantities with their comparisons; `children descendants`; `today now`;
`resolve()` (across open files and contained resources); `extension(url)`; and `memberOf()`. The validator runs the
specification's invariants with it (`htmlChecks()`, for narratives, accepts any `<div>`).

![The FHIRPath tab: blood pressures over 140 systolic, as dates and values](Screenshots/fhirpath.png)

### Validation

Against the R4 definitions: unknown elements; an array where one value belongs, and the other way round; missing
required elements; values in the wrong format (dates that don't exist, ids, codes, booleans and numbers written as
text); empty values; codes outside a required value set (in `code`, `Coding` and `CodeableConcept`); references of the
wrong form or to a type the element doesn't allow, and references that lead to nothing open (a warning); Bundle rules
(each `fullUrl` once, requests in transactions); and the specification's invariants, for each resource and each
complex type inside it. `samples/invalid-bundle.json` has one of each.

![The Problems tab: the planted errors in invalid-bundle.json, from a duplicate fullUrl to the obs-6 and per-1 invariants](Screenshots/problems.png)

### References

![The References tab: an encounter with the six observations and the report that refer to it, and the patient, practitioner and clinic it refers to](Screenshots/references.png)

### Commands that write files

File › Save As JSON, XML or NDJSON (the file or server result in another format), Save Resource (the one on show),
**Merge Open Files into a Bundle**, **Split Bundle into Files** (each resource as `Type-id.json` in an empty folder),
**De-identify…** and the exports (the tree, the chart, search results and problems, as .csv or .xlsx). None writes
over the file it came from. XML is written in the definitions' element order and reads back to the same JSON.

## De-identifying

FHIR resources are patients' records. **De-identify…** saves a copy with the identifiers HIPAA's Safe Harbor method
lists replaced, so a file can be shared with a vendor, attached to a ticket, used as test data or read by an AI model:

| What | Where | Becomes |
|---|---|---|
| People's names | Patient and RelatedPerson names, and their contacts' | A made-up name; practitioners' and organisations' names stay |
| Identifiers | Identifiers, resource ids (and every reference and `fullUrl` that uses them), `Coverage.subscriberId`, claim and encounter numbers, Bundle links | A stand-in of the same shape, still a valid id, so references still resolve |
| Addresses | People's addresses | A made-up street; `ANYTOWN`; the ZIP code's first three digits |
| Phone numbers and e-mail | People's telecom | Stand-ins |
| Dates | Every date and dateTime | Moved back by 30 to 180 days, the same for everything about one patient, so intervals stay true; anyone over 89 is shown as 90; a date that can't be (`1985-02-30`) loses its digits and stays invalid |
| Free text | Narratives and notes | `Narrative removed` / `NOTE REMOVED` |

The stand-ins are consistent: the same id, name or record number gets the same replacement everywhere, in every file
de-identified in one session, JSON, XML and NDJSON alike, so a Bundle's references and an NDJSON export's subjects
still lead to the right patient, and the copy still validates. They come from a keyed hash with a random key that is
never saved. Codes, results, units and structure stay; NDJSON stays NDJSON.

From the command line, one file or a whole folder, with one key for the lot:

```
AVAFHIRExplorer --deidentify everything.json everything-deidentified.json
AVAFHIRExplorer --deidentify export/ deidentified/
```

It never writes over a file that exists. It covers the places FHIR resources carry people's details, but it can't know
what a sender put in a local extension: check the result before you share it.

## AI: the chat and agents

![The AI Chat on a local model: asked how the patient's diabetes control has changed, it lists the patients, reads the chart, finds the latest HbA1c, selects it in the window and answers](Screenshots/ai-chat.png)

**The AI Chat** (F12, or AI › AI Chat) docks on the right. Ask about the FHIR files in the working folder: "tell me
this patient's story", "why doesn't invalid-bundle.json validate?", "how has their HbA1c moved?", "make a transaction
of this patient's records". The model reads the files with the same tools outside agents get, shows you what it means
by selecting resources and elements in the window, and answers in plain words with the resource and element each
answer rests on. Each tool call shows in the panel as it happens. The **Timeline** lists each reply that changed what
the window shows or wrote files; **Undo this reply** puts the view back (files it wrote are kept). **History** keeps
past chats if you tick Keep chat history.

Setup… chooses the model, through either of two APIs:

- **Anthropic API**: Claude (Opus, Sonnet or Haiku), with your Anthropic API key (Key…, or the
  `ANTHROPIC_API_KEY` environment variable). Or give **Server** the address of a model server on this computer or
  your network that speaks the same API, such as **LM Studio** (`http://localhost:1234`) or **Ollama**
  (`http://localhost:11434`), and the model's name there. A local server needs no key.
- **OpenAI-compatible**: LM Studio (`http://localhost:1234/v1`), Ollama (`http://localhost:11434/v1`), vLLM,
  llama.cpp, a server elsewhere on your network, OpenAI or another cloud service, or a company gateway.

![Setup: the chat's model and server](Screenshots/ai-chat-setup.png)

For a small local model, tick **Core tools only** (12 tools in place of 32; small models choose better among fewer),
and leave **Model sees pictures** off unless it's a vision model. A model on your own computer sends nothing anywhere
and costs nothing; Claude's use is counted as it goes, with an estimated cost per chat, daily and monthly totals, and an
optional budget.

**Protected health information.** Unless you turn on **AI › Let AI Agents See Real Values**, everything an agent reads
is de-identified as it is read, from files and from the server alike, with one key for the program's run (so
stand-ins match from call to call and between the chat and outside agents). Agents see stand-in ids too, so they name
resources by number or type, or by the ids their own answers gave them. Every answer says `"deidentified": true` or
`false`. The window always shows you the real values. Start with `--deidentify` and agents get de-identified values
whatever the setting; `--real` lets them see real values for that run. The tests check that no tool result (and no
file an agent writes) contains any of the samples' real names, identifiers, ids, addresses, phone numbers or dates
while de-identification is on. Point real values only at a model your organisation may send PHI to.

**Agents outside the program.** Claude Code, Claude Desktop or any MCP client can work with the open window: turn on
AI › Allow AI Agents (MCP), then add the server, for Claude Code:

```bash
claude mcp add avafhirexplorer -- /path/to/AVAFHIRExplorer --mcp --attach
```

Attached, agents can read the FHIR server you connected to on the Server tab. Without `--attach`,
`AVAFHIRExplorer --mcp --root FOLDER [--server URL [--server-token TOKEN]]` is a server with no window, reading that
folder (and that FHIR server), de-identified unless `--real`. AI › Connect an Agent also opens a network door (MCP over
HTTP, port **8781**, with an access token, or `AVAFHIRExplorer --mcp --http 8781` headless, with the token from
`--token` or `AVAFHIREXPLORER_MCP_TOKEN`) for agents on other computers. `AVAFHIRExplorer --mcp --help` lists the
options.

**The tools** (32). Everything reads, except that agents may write new files inside the working folder (never over one
that was there) and select things in the window. Server tools only ever send GET requests.

| Group | Tools |
|---|---|
| Files and resources | `list_files`, `list_resources`, `get_resource` (JSON, or the tree with definitions and references resolved) |
| Finding and checking | `search` (FHIR search syntax across files), `fhirpath`, `validate` |
| Patients | `list_patients`, `patient_chart` (sections, and results as trends), `patient_timeline` |
| References | `references` (to and from a resource), `find_broken_references` |
| Definitions | `describe_type`, `describe_element` (with a required value set's codes), `list_search_parameters` |
| The server | `server_info` (its CapabilityStatement), `server_search` (search, read, history, `$everything`; pages; `save_as` a file) |
| The view | `render_view` (a picture with an element highlighted), `get_view`, `show_in_view` |
| New files | `convert_file` (JSON, XML, NDJSON), `make_bundle` (collection, transaction or batch, optionally from a search), `split_bundle`, `deidentify_file`, `export` (search, chart, results, problems, tree, FHIRPath to .csv/.xlsx) |
| Working in steps | `batch`, `get_recording`, `save_steps` and `run_steps` (a session's calls kept with `${parameters}`), `checkpoint`, `diff`, `render_checkpoint`, `restore_checkpoint` |

**Recipes** (MCP prompts, 6): a patient's story, validating a file and explaining the fixes, a lab result over time,
a transaction Bundle to load a patient, a de-identified extract, and exploring a file with FHIRPath. Each is a
step-by-step plan with the exact tool calls; the tests run every one, call by call, on the de-identified samples.

## Trying it

Open the files in [`samples/`](samples): `patient-everything.json` (a `$everything` searchset of 55 resources for one
patient with diabetes and hypertension: a year of visits with blood pressure, weight, heart rate, HbA1c and glucose,
conditions, medications, immunizations, an allergy, a procedure and a lab report), `observations.ndjson` (a bulk
export of heart rates for two patients), `admission-bundle.json` (a cardiac admission, 16 resources),
`claim-bundle.json` (a claim and its explanation of benefit), `transaction.json`, `patient.xml`, and
`invalid-bundle.json` (a problem of every kind). Every patient, identifier and address in them is invented. Don't add
real files to the repository. Public test servers such as `https://hapi.fhir.org/baseR4` work on the Server tab (they
hold made-up data, and anyone can read it).

## Building

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet build AVAFHIRExplorer.slnx
dotnet run --project src/AVAFHIRExplorer [files]
dotnet run --project src/AVAFHIRExplorer -- --mcp --root samples                  # the MCP server, de-identified
dotnet run --project src/AVAFHIRExplorer -- --deidentify samples /tmp/deidentified
dotnet test AVAFHIRExplorer.slnx
python3 tools/make_definitions.py DEFINITIONS_FOLDER                              # rebuild the R4 definitions
```

**The icon** (the app's own): resources and the references between them, as the reference graph draws them, a
patient in the middle linked to four resources about them. It is drawn in
`src/AVAFHIRExplorer/Assets/Icon/AppIcon.svg` (and `AppIcon-small.svg`, simpler, on a pixel grid for 16 to 24 px);
`make-icons.sh` beside them renders `AppIcon.ico` (the Windows .exe's `ApplicationIcon`, and every window's icon by
`App`'s style), `AppIcon.png` (the Linux desktop entry's) and `AppIcon.icns` (the macOS app bundle's). The macOS builds
are made on a Mac (`macos-15` in CI): the program goes in `AVAFHIRExplorer.app` with the icon and
`packaging/macos/Info.plist`, and `codesign` seals the whole bundle (ad hoc). CI also checks every download is one
file with everything inside (`tools/check_single_file.py`) and that every Windows `.exe` carries the icon
(`tools/check_exe_icon.py`).

## Testing

The tests cover the R4 definitions; reading JSON, XML and NDJSON; XML both ways (every sample comes back the same);
Bundles made and split; FHIRPath; search (parameters, prefixes, modifiers, chains, includes, sorting); validation (each
planted problem, and none in the good samples); the chart and its trends; references; exports; the server client
against an in-process fake server (GET only, paging, its own host only, de-identified pages); de-identification (the
same stand-ins across files and formats, references still resolving, per-patient date shifts, the command line); every
MCP tool through a real MCP client; every recipe call by call; the no-leak test; the chat on scripted fakes of both
model APIs; the window, headless; and the pipe and network doors. No real model, key, server or user settings are
used. Two kinds of test are opt-in:

```bash
FHIR_LIVE_SERVER=http://localhost:11434 FHIR_LIVE_MODEL=qwen3:1.7b dotnet test --filter LiveModelTests
FHIR_SHOTS=/tmp/shots dotnet test --filter Screenshots
```

The first runs the chat on a real model through both APIs. The second writes the README's pictures.

## Project structure

- `src/AVAFHIRExplorer.Core`: no user interface code.
  - `Definitions/`: `R4` (the compiled R4 definitions, `r4.json.gz`, embedded: types, elements, value sets, search
    parameters, invariants).
  - `Fhir/`: `FhirDocument` (Bundles, single resources and NDJSON; references; the JSON text with each element's
    place in it), `FhirXml` (XML both ways), `Bundles` (making Bundles and NDJSON), `FhirDescriptions`.
  - `FhirPath/`: the parser and the engine.
  - `FhirFile` and `FhirLibrary` (open files, resolving references across them), `Search`, `Validation`, `Chart`,
    `References`, `Tree`, `Export`, `Deidentifier` and `DeidentifyCommand`, `Server/FhirClient`.
- `src/AVAFHIRExplorer.Mcp`: the MCP server: its tools (`FhirTools*.cs`), recipes, the working folder (`Workspace`),
  hosting, the pipe and network doors and the `--mcp` command line.
- `src/AVAFHIRExplorer`: the window (`MainWindow*.cs`, built in code), the trend and reference graphs (`Graphs`), the
  JSON view and the agents' pictures (`RawText`), `Agents/`: the AI Chat, the window's side of the doors, `--mcp`
  with no window, and the settings; `DesktopEntry` (`install-desktop`) and `Assets/Icon/`.
- `tests/AVAFHIRExplorer.Tests`: xUnit v3, with Avalonia.Headless for the window.
- `tools/`: `make_definitions.py` (the R4 definitions) and `make_samples.py` (the made-up samples).
- `samples/`: the made-up files.

## Licence

MIT. See [LICENSE](LICENSE). The FHIR R4 definitions are HL7's, published under CC0.
