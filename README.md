# Parametrus

Visual programming for structural modelling. Parametrus is a node-graph editor with a data engine for lists and data trees
that drives **Tekla Structures**, **FreeCAD** and **Blender** from the same graph: beams, columns, plates, bolts, welds,
components, attributes and grids in the model, plus drawings (GA, single part, assembly, views, dimensions, marks,
texts) in Tekla. A [DetailCraft](#detailcraft-setup-prototype) host exists as a prototype (members and plates only).

- One cross-platform app (Avalonia) for Windows and Linux, one active host per session
- 219 built-in nodes (math, logic, lists, sets, trees, text, geometry, host nodes), see [docs/NODES.md](docs/NODES.md)
- "Live" objects: re-solving updates the objects created before instead of inserting new ones
- C# and Python script nodes, custom nodes without code, plugin DLLs
- Import and export of `.gh`-file definitions (export: custom nodes become clusters) - not fully supported yet
- Same `.prmtrs` file, same result in all hosts
- AI agents can write `.prmtrs` files: format reference in [AGENTS.md](AGENTS.md), node catalogue as JSON
  ([docs/node-catalog.json](docs/node-catalog.json)) and a headless checker (`parametrus-cli validate`) and an MCP server (`parametrus-mcp`, [docs/AGENT-MCP.md](docs/AGENT-MCP.md))

![Parametrus editor with a portal frame, connected to Blender](docs/images/editor-blender.png)

## Why a node graph instead of a plain CAD MCP server

A plain MCP server for a CAD program lets an AI call the program's functions one by one. With Parametrus the AI builds or
changes a node graph, and the graph builds the model.

- **The logic stays.** The result is a `.prmtrs` file, not a chat history: open it, change a parameter and solve again,
  without any AI.
- **Changes update the model.** Solving again updates the objects the graph created before instead of adding new ones.
- **One graph, many parts.** Repetitions and variants are lists in the graph, not one tool call per part.
- **The AI does not write into the model.** Its [MCP tools](docs/AGENT-MCP.md) read and edit graphs only. By default it has
  to preview a change before writing it, and after a change the editor does not solve a graph that writes into a model:
  you press F5.
- **Checked before anything is created.** The AI can validate a graph and look at computed values without a CAD program.
- **Changes can be taken back.** Undo in the editor, and a version history for saved graphs.
- **Not tied to one program.** The same graph runs in Tekla Structures, FreeCAD and Blender (DetailCraft as a prototype).

## Quick start

```bash
dotnet build src/Parametrus -c Release
# Windows (all hosts incl. Tekla):
src\Parametrus\bin\Release\net48\Parametrus.exe --host tekla examples\portal-frame.prmtrs
# Linux / Windows without Tekla:
src/Parametrus/bin/Release/net8.0/Parametrus --host freecad examples/portal-frame.prmtrs
```

Without `--host`, a start window asks for the host program.

## Repository layout

```
Parametrus.sln
├─ src/Parametrus.Core                     netstandard2.0  graph, solver, DataTree/DataPath, conversion, geometry, JSON format, input nodes, hosting
├─ src/Parametrus.Nodes.Standard           netstandard2.0  math, logic, lists, sets, trees, text, geometry (no host dependency)
├─ src/Parametrus                          net48 + net8.0  the Parametrus app: Avalonia editor + all hosts (Tekla only net48/Windows)
├─ src/Parametrus.Editor.Avalonia          net48 + net8.0  cross-platform editor (Avalonia, Linux/Windows/macOS; frame UI in XAML)
├─ src/Parametrus.Scripting                                C# (Roslyn) and Python (IronPython) script nodes
├─ src/Parametrus.Tekla                    net48           Tekla nodes (model + drawing), object tracking, type conversion
├─ src/Parametrus.Bridge                   netstandard2.0  shared base for Python bridge hosts: TCP/JSON client, object tracking, node logic
├─ src/Parametrus.FreeCAD                  netstandard2.0  FreeCAD nodes (IDs/names only, logic from Parametrus.Bridge)
├─ src/Parametrus.Blender                  netstandard2.0  Blender nodes (IDs/names only, logic from Parametrus.Bridge)
├─ src/Parametrus.DetailCraft              netstandard2.0  DetailCraft nodes (prototype): members and plates via CadCraft Studio
├─ src/Parametrus.Editor                   net48 library   legacy WPF editor (no longer used by any launcher)
├─ src/Parametrus.Agent                    net8.0          agent tools: graph patch + diff, validate, outputs, version history (no UI)
├─ src/Parametrus.Mcp                      net8.0          parametrus-mcp: MCP server (stdio) on the agent tools (see docs/AGENT-MCP.md)
├─ src/Parametrus.Cli                      net8.0          parametrus-cli: validate .prmtrs files, solve without host, node catalogue (see AGENTS.md)
├─ freecad/ParametrusBridge                Python          FreeCAD add-on: socket server inside FreeCAD (127.0.0.1:47800)
├─ blender/parametrus_bridge               Python          Blender add-on: socket server inside Blender (127.0.0.1:47801)
├─ tests/Parametrus.Core.Tests             net8.0          xUnit tests for core + standard nodes (run without any host)
├─ tests/Parametrus.Editor.Avalonia.Tests  net8.0          headless UI tests of the editor (Avalonia.Headless)
├─ tests/Parametrus.FreeCAD.Tests          net8.0          integration tests against a real FreeCAD (freecadcmd)
├─ tests/Parametrus.Blender.Tests          net8.0          integration tests against a real Blender (blender -b)
├─ tests/Parametrus.DetailCraft.Tests      net8.0          against a stand-in for CadCraft Studio (+ live tests)
├─ tests/Parametrus.Cli.Tests              net8.0          node catalogue up to date, validator, all examples valid
├─ examples/                                          portal frame, beam from picked point, stair tower EXC2, host compatibility check
├─ examples/agents/                                   small commented examples of the file format
├─ tools/ghimport/                                    .gh → .prmtrs converter (Python reference + gh2parametrus.exe)
├─ docs/NODES.md                                      node catalogue
├─ docs/node-catalog.json                             node catalogue as JSON (generated: ports, types, defaults, state)
└─ AGENTS.md, llms.txt                                file format and workflow for AI agents
```

The core knows nothing about any host. A host is just a node library loaded via reflection at start-up
(`NodeRegistry.LoadFrom`). More libraries: put a DLL with `[Node]` classes into the `plugins/` folder.

## One app, several hosts

There is one application, **Parametrus** (`src/Parametrus`). Exactly one host is active per session and only its node library is
loaded. Everything host-specific goes through `Parametrus.Core.Hosting.IHostAdapter` (connection state, diagnostics, which
nodes change the model, extra commands in the *Solution* menu).

| Host | Node library | Connection | Available on |
|---|---|---|---|
| Tekla Structures | `Parametrus.Tekla` (`tekla.*`) | Tekla Open API (remoting) | Windows build (net48) only |
| FreeCAD | `Parametrus.FreeCAD` (`freecad.*`) | ParametrusBridge add-on, TCP/JSON on 127.0.0.1:47800 | Windows, Linux |
| Blender | `Parametrus.Blender` (`blender.*`) | parametrus_bridge add-on, TCP/JSON on 127.0.0.1:47801 | Windows, Linux |
| DetailCraft (prototype) | `Parametrus.DetailCraft` (`detailcraft.*`) | CadCraft Studio's local MCP server (no add-on) | Windows, Linux |

Host selection: `--host tekla|freecad|blender|detailcraft`, otherwise the start window. Switch via *Solution → Host programs*
(Parametrus restarts and reopens the current file).

**Several hosts at once:** tick more than one program in the start window or pass `--host tekla,freecad,blender`. Every
host keeps its own connection (status bar shows all). Beam, Column, Poly Beam, Plate, ... then exist once and create
their objects in all *connected* hosts at the same time (the hosts work in parallel, each tracks its own objects).
Right click on such a node > *Target: …* chooses the programs per node. The object output carries one object per host;
a node that needs a Tekla part or a FreeCAD object picks the matching one. Nodes without a counterpart in every host
(presets, Get/Set property, ...) use the first selected host. Thanks to the host groups (see below) every host opens files made with
the others.

Adding a host = new node library + adapter + an entry in `src/Parametrus/Program.cs`, without changes to editor or core.

FreeCAD and Blender also share `Parametrus.Bridge`: the node classes (Beam, Column, Plate, Box, …, Object Info, Python)
exist there once, generically; each host only declares `[Node("<host>.…")] class X : BridgeBeamNode<Obj, Binding> { }`.
Both Python bridges speak the same protocol (commands `beam`, `column`, `plate`, `solid`, `boolean`, `list`, `details`, …;
lengths always in mm). A new Python-capable host therefore only needs a bridge add-on and a binding class.

### DetailCraft setup (prototype)

1. Start [CadCraft Studio](https://github.com/getcadcraft/studio), open DetailCraft and allow reading and
   editing under *Settings > Assistants*. Nothing has to be installed: Parametrus finds the running Studio through its
   `connect.json` (override with `CADCRAFT_CONNECT_FILE`).
2. Start Parametrus with host DetailCraft (or `--host tekla,detailcraft`).

So far only Beam, Beam from Line, Column, Poly Beam (one straight beam per segment), Contour Plate, the position pickers and part attributes exist. Profiles come from
DetailCraft's catalogue (IPE, HEA, HEB, UPN, equal angles, SHS/RHS/CHS and cold-formed hollow sections, flats). UPE and
HEM are not in it: add a custom profile of the same name in DetailCraft once (the node's error message lists the sizes).
Bolts, welds, connections and drawings have no nodes yet, and class is not transferred. Parametrus only changes or deletes a member that still has the type and end points it was given.

**Contour plates.** A rectangle is an ordinary plate member. DetailCraft's assistant tools take no outline, so for any other
shape also tick *Settings > Assistants > "Press buttons and take pictures of the window"*. Parametrus then draws the plate
with DetailCraft's "Plate by outline" command and moves it into place (about 2 s per plate; the Properties panel must be
visible, and the view is left looking from the top). This permission lets every connected assistant do anything you can do
with the mouse, including saving and exporting. Without it, right-angled outlines are split into rectangles and other
shapes are refused. Changing the shape of a drawn plate draws it anew, so holes or welds added to it by hand are lost;
moving it keeps them. Chamfers are not applied.

### FreeCAD setup

1. Start Parametrus with host FreeCAD. Parametrus installs the bridge addon itself at every start (copies `freecad/ParametrusBridge` to
   `%APPDATA%\FreeCAD\Mod` and every version folder such as `...\FreeCAD\v1-1\Mod` or `...\FreeCAD\v26-3\Mod`, on Linux
   `~/.local/share/FreeCAD/Mod`, and updates existing copies). Alternatively copy the folder `FreeCAD\ParametrusBridge` next to the exe manually.
2. Restart FreeCAD (1.0+). The bridge starts automatically (report view: "Parametrus bridge … listening on 127.0.0.1:47800").
   Commands `Parametrus_StartBridge`/`Parametrus_StopBridge` via *Tools → Customize*; autostart/port via the parameters
   `BaseApp/Preferences/Mod/ParametrusBridge` (`Autostart`, `Port`).
3. The Parametrus status bar shows "FreeCAD 1.1.0 connected (Bridge 0.8.2)" (click it to check the connection again). Change the port with the environment variable `PARAMETRUS_FREECAD_PORT` (both sides).

FreeCAD nodes (category *FreeCAD*): Beam, Column, Plate (BIM/Arch structure with a profile from the FreeCAD catalogue
such as HEA200/IPE300 or parametric `R200x100`, `PL20*200`, `RHS200x100x8`, `CHS114.3x6`, `D60`), Box, Cylinder, Sphere,
Extrude, Polyline, Boolean, Objects, Selected Objects, Object Info, Get/Set Property, Delete Objects, FreeCAD Python,
Document, Recompute, Save Document. Created objects are tracked as in Tekla: re-solving updates the same objects,
surplus ones are deleted, `Run = false` leaves them unchanged.

**IFC:** Beam, Column, Poly Beam and Contour Plate carry IFC data (shared table `parametrus_ifc.py`, Blender copy `ifc.py`):
IFC type (IfcBeam/IfcColumn/IfcPlate), material, `Pset_BeamCommon`/`Pset_ColumnCommon`/`Pset_PlateCommon` (Reference =
profile, LoadBearing), `Parametrus Common` (Name, Profile, Material, Class, Finish, Phase, prefixes, user attributes) and
`Parametrus Quantity` (Length, Height, Width, CrossSectionArea, OuterSurfaceArea, GrossSurfaceArea, Volume, Density, Weight;
SI units; weight from the table cross-section incl. root radii and the density of the grade). Export with
*File → Export → "IFC with Parametrus quantities (\*.ifc)"*: FreeCAD's IFC export without Parametrus' hidden helper objects,
shared members (App::Link) as clones of their master, plus `Qto_*BaseQuantities` and the part name as IFC Name.
FreeCAD's plain "IFC" export type writes no geometry or material for App::Links ("share equal beams" in the Solution
menu); use the Parametrus export type or switch sharing off. In Blender the same sets are custom properties of the object
(`ifc_type`, one dictionary per set).

**Bolt Group (optional addons):** the *Bolt Group* node needs the FreeCAD addons *Fasteners* and
[AET4FreeCAD](https://github.com/Lukas-Wieser/AET4FreeCAD) (both via the Addon Manager). After an update of the Fasteners
workbench check that AET4FreeCAD is still installed and install it again if it is missing, then restart FreeCAD.
Otherwise the node reports "AET4FreeCAD is not installed … No module named 'FstGarnitur'".

### Blender setup

1. Start Parametrus with host Blender. Parametrus installs the bridge addon itself at every start (copies `blender/parametrus_bridge` to
   `%APPDATA%\Blender Foundation\Blender\<version>\scripts\addons`, on Linux `~/.config/blender/<version>/scripts/addons`;
   Blender must have been started once before) and enables it once in Blender's preferences.
2. Start Blender normally or with *Solution → Blender → Start Blender with bridge* (`blender --addons parametrus_bridge`).
   Panel in the 3D view: sidebar → *Parametrus* (start/stop). Port in the add-on preferences or `PARAMETRUS_BLENDER_PORT`.
3. Units: Parametrus works in mm, Blender in m (factor 0.001, `PARAMETRUS_BLENDER_SCALE`). Everything returned by the bridge is in mm.

Blender nodes (category *Blender*): the same as for FreeCAD; beams/columns/plates are meshes (profiles: I/H catalogue
HEA/HEB/HEM/IPE or parametric, additionally `I300x150x7x10`), Boolean with the exact solver, Get/Set Property also for
paths (`location`, `data.name`) and custom properties, material with colour (`#RRGGBB`).

### Steel sections (FreeCAD and Blender)

Own section table `blender/parametrus_bridge/profiles.py` (identical copy `freecad/ParametrusBridge/parametrus_profiles.py`, a test
checks they match), written by hand from the standards and checked against public manufacturer tables; sources in the
file header.

| Series | Standard | Notation |
|---|---|---|
| HEA, HEB, HEM, IPE | EN 10365 | `HEA200`, `HE 200 A`, `IPE300` |
| UPN, UPE | EN 10365 | `UPN200` (`U200`), `UPE200` |
| L equal/unequal | EN 10056-1 | `L100x10`, `L100x65x8` |
| Cold-formed hollow sections | EN 10219-2 | `CFRHS100x5`, `CFRHS200x100x8` |
| Hot-finished hollow sections | EN 10210-2 | `HFRHS100x5`, `HFRHS200x100x8` |
| Circular hollow sections | EN 10210-2 / 10219-2 | `CHS114.3x5` |
| Bent sections C, Z (lipped), U, L | common stockist sizes | `C200x70x20x2`, `Z200x70x20x2`, `KU200x80x3`, `KL80x60x4` |
| Cold-formed CFU, CFC (= KC), CFS (sigma), CFO (omega), CFL | parametric only | `CFU200x80x3`, `CFC60*40*15*3` (h×b×lip×t), `CFS180*60*20*2`, `CFO140*120*4` (h×b×t, foot flange b/4; or `CFO140*120*30*4`), `CFL80x60x4` |

Bent sections and hollow sections also accept arbitrary dimensions (same notation). Hollow sections are modelled with
corner radii per standard (CF: ro = 2t/2.5t/3t, HF: ro = 1.5t), rolled and bent sections with sharp edges, UPN with
parallel flanges (mean flange thickness). Names not in the table are looked up in FreeCAD's own catalogue.

**Performance:** identical beams/columns (profile, length, attributes) share one geometry: in FreeCAD as App::Link to a
hidden master (group "Parametrus shared parts"), in Blender as shared mesh data. Can be switched off via
*Solution → FreeCAD/Blender → Identical members …*. Python code in FreeCAD then sees links (`o.getLinkedObject(True)`).
Properties are only written when they change (otherwise FreeCAD recomputes everything).

Tests: `dotnet test tests/Parametrus.Blender.Tests` starts `blender -b` (path via `PARAMETRUS_BLENDER_EXE`);
`dotnet test tests/Parametrus.FreeCAD.Tests` starts `freecadcmd` with the bridge (path via `PARAMETRUS_FREECADCMD`), without
FreeCAD only the offline tests run.

### Same file, same result in all hosts

Beam, Column, Poly Beam, Contour Plate and the position pickers (Position Plane, Rotation, Position Depth, Part
Position, Class) exist for Tekla, FreeCAD and Blender with identical ports (order, names, defaults as in Tekla). On
load, a node ID of another host is mapped to the current one (`Parametrus.Core.Hosting.HostNodes`, e.g.
`tekla.model.beam` ↔ `freecad.bim.beam` ↔ `blender.struct.beam`), so a `.prmtrs` file yields the same parts everywhere.

- Sections: shared table `profiles.py`/`parametrus_profiles.py` (also R, PL, RHS, D, I parametric).
- Placement follows the Tekla rules, implemented once in `member_frame`/`polybeam_rings`/`plate_solid` (work plane = global XY):
  depth direction F = global Z perpendicular to the axis (vertical members: −X), plane direction L = F × axis (left).
  Rotation TOP: profile top = F, FRONT = −L, BACK = +L, BELOW = −F. Plane LEFT/RIGHT and depth FRONT/BEHIND shift by
  half the profile extent, plane/depth offset along +L/+F, rotation offset rotates about the reference line.
- Plate: thickness from the profile (PL20), chamfers per corner, normal +Z (otherwise from the point order).
- Class → colour as the Tekla standard class colours; name, class, prefixes and finish as object properties.
- Check file: `examples/host-compat-check.prmtrs` (expected bounding boxes in the text box). Verified by tests in FreeCAD
  and Blender; still to be compared in Tekla (sign of offsets, orientation of U/L sections, PL orientation).

| Portal frame from the graph above in Blender | Stair tower EXC2 (`examples/stair-tower-frame-exc2.prmtrs`) in FreeCAD | Stair tower in DetailCraft (prototype, without bolts) |
|---|---|---|
| ![Portal frame in Blender](docs/images/blender-portal.png) | ![Stair tower in FreeCAD](docs/images/stair-tower-freecad.png) | ![Stair tower in DetailCraft](docs/images/stair-tower-detailcraft.png) |

## Linux

On Linux Parametrus (target `net8.0`) runs with the hosts FreeCAD and Blender: same graphs, nodes and bridges as on Windows,
same editor features.

```bash
dotnet build src/Parametrus -c Release   # on Linux net8.0 only
src/Parametrus/bin/Release/net8.0/Parametrus --host freecad examples/my-graph.prmtrs
# self-contained package (no installed .NET needed):
dotnet publish src/Parametrus -c Release -f net8.0 -r linux-x64 --self-contained
```

- The host program is searched via `PARAMETRUS_FREECAD_EXE` / `PARAMETRUS_BLENDER_EXE`, `/usr/bin`, `/usr/local/bin`, Snap,
  Flatpak, `PATH` and AppImages in `~/Applications` or `~/Downloads`.
- On Windows there are net48 (with Tekla) and net8.0 (without Tekla) builds.
- Headless check: `xvfb-run Parametrus --host freecad --screenshot out.png graph.prmtrs` loads, solves and saves an image of the window.
- User settings and the component library live in `~/.config/Parametrus` (`%AppData%\Parametrus` on Windows).

## Updates and installer

*Help → Updates → Check now…* asks the GitHub releases of this repository (one anonymous request, nothing is sent about you)
and shows the release notes with a **Download** button; Parametrus never downloads or installs anything by itself. At start
the check runs at most once a day. Switch it off under *Help → Updates → Check at start* or with the environment
variable `PARAMETRUS_NO_UPDATE_CHECK=1`. *Update channel*: Stable (releases only) or Beta (also pre-releases).

Windows releases contain an installer (`parametrus-v<version>_win-x64-setup.exe`, Inno Setup, `installer/parametrus.iss`) that asks
for **all users** (Program Files, admin rights) or **this user only** (`%LocalAppData%\Programs\Parametrus`, no admin rights).
Close Parametrus before updating and start it after Tekla. The FreeCAD/Blender bridges are updated by Parametrus itself at the
next start. Release: push a tag `vX.Y.Z` (`-beta.1` suffix = pre-release); the *Release* workflow builds zip, installer
and `SHA256SUMS` as a draft release. Locally: `tools\make-release.ps1 -Version X.Y.Z`.

## Build

Requirements: .NET SDK 8 (also builds the net48 projects). Tekla Structures for the Tekla nodes, FreeCAD 1.0+ or
Blender for the other hosts.

```powershell
dotnet build Parametrus.sln -c Release
dotnet test  tests/Parametrus.Core.Tests
dotnet test  tests/Parametrus.Editor.Avalonia.Tests
```

**Tekla version:** `Directory.Build.props` sets `TeklaVersion` (default `2026.0.3`). Adjust it to the installed version
or override it at build time: `dotnet build -p:TeklaVersion=2024.0.4`.

**Tekla DLLs are referenced directly from the Tekla installation and are never shipped.**
`Parametrus.Tekla` references `Tekla.Structures*.dll` from `$(TeklaBinDir)` (default `C:\TeklaStructures\2026.0\bin` if it
exists, otherwise `C:\Program Files\Tekla Structures\2026.0\bin`; change via `TeklaInstallVersion`/`TeklaBinDir` in
`Directory.Build.props` or `-p:TeklaBinDir=...`) with `Private=false`. This uses exactly the version of the installed
Tekla, which the remoting connection to the open model requires. Without an installation (build server) it compiles
against the NuGet package `$(TeklaVersion)` only. A build message shows which source is used.

At runtime `TeklaAssemblyResolver` loads the DLLs from:
0. the `TeklaBinDir` used at build time
1. environment variable `PARAMETRUS_TEKLA_BIN`
2. `parametrus.settings.json` → `TeklaBinPath`
3. the folder of the running `TeklaStructures.exe`
4. registry `HKLM\SOFTWARE\Trimble\Tekla Structures`
5. `C:\Program Files\Tekla Structures\<version>\bin` and `C:\TeklaStructures\<version>\bin`

If something goes wrong: *Solution → Tekla → Diagnostics* shows the search folders and load errors.
Without Tekla the editor still starts; all non-Tekla nodes work, Tekla nodes report "not connected".

## Data model

- **DataTree**: ordered branches (`DataPath` such as `{0;2}`), each branch is a list of items (null allowed).
- **Access per input**: `Item` (node is called per item), `List` (per branch), `Tree` (once with everything).
- **Matching** (per node, context menu "Matching"): *Repeat last* (repeat the last item, default), *Stop at shortest*,
  *All combinations*. Branches are matched the same way; the output path comes from the input with the most branches.
  List outputs are fanned out to `{path;i}` automatically when there are several item iterations.
- **Port modifiers** (right-click an input or output): change the data tree on its way into the node (input) or out of
  it (output, applied before the data goes on to every connected node). Collapse and Separate exclude each other;
  Compact and Reverse can be added to either. Order: Collapse/Separate → Compact → Reverse. Each active modifier
  shows a small badge next to the port name: Collapse (blue, three lines into one), Separate (violet, one line into
  three), Compact (teal, arrows towards a bar), Reverse (orange, two opposite arrows); the port tooltip lists them.

  | Modifier | Effect | Example |
  |---|---|---|
  | **Collapse** | All items of all branches into one list in branch `{0}`, in branch order | `{0}: a, b` · `{1}: c` → `{0}: a, b, c` |
  | **Separate** | Every item gets its own branch: index of the item appended to its path (empty branches stay, null items get a branch too) | `{0}: a, b` → `{0;0}: a` · `{0;1}: b` |
  | **Compact** | Removes path indices that are the same in all branches; at least one index remains, a single branch keeps its first index. The result depends on the whole tree: one more branch can change the other paths | `{0;2;0}`, `{0;2;1}` → `{0}`, `{1}` · single `{1;0}` → `{1}` |
  | **Reverse** | Reverses the item order in every branch (paths stay) | `{0}: a, b, c` → `{0}: c, b, a` |

  The behaviour follows the .gh file format exactly, so imported and exported files give the same trees.
- **Port expressions** (right-click an input or output → "Expression…"): a formula applied to every item, with the item
  as `x` (e.g. `x - 1`, `x * 2`, `round(x)`; same functions as the Formula node). Applied after the modifiers, on
  inputs to the collected data (wired or stored), on outputs before the data goes on. Numbers, integers, booleans and
  numeric text work; integers stay integers when the result is whole, booleans stay booleans (non-zero = true), null
  stays null. Other data gives an error on the node. A green "f" badge next to the port name shows it; the tooltip
  shows the formula. Saved as `inputs[].expression` / `outputs[].expression`; in .gh files it is the expression of the
  parameter, so import and export keep it on the port instead of adding a Formula node.
- **Stored values**: unconnected inputs keep persistent values (right-click → "Set value(s)…").
- **Type conversion** centrally via `ValueConverter` (text → number, point ↔ vector, Tekla point ↔ Point3, GUID → ModelObject, enum from text, …).

## Live objects

Creating model nodes (Tekla: Beam, Column, Plate, Bolts, Weld, Component, Connection, Cuts, Grid; FreeCAD/Blender: all
creating nodes) remember the IDs of their objects per iteration (stored in the `.prmtrs` file):
- re-solving → existing objects are **modified**, not inserted again;
- fewer results → surplus objects are deleted;
- `Run = false` → objects stay unchanged;
- deleting the node → its objects are deleted (can be switched off in the context menu); closing/reloading a file deletes nothing;
- context menu: "Delete created Tekla objects", "Release Tekla objects" (objects stay, the link is dropped);
- copied/pasted nodes do not take over the link.

Tekla coordinates are global (the nodes switch to the global work plane while solving and restore it afterwards).
Drawing nodes only create when `Run = true` (e.g. with a *Button*) and replace their own objects on the next run.

## Editor

| Light colour mode | Node suggestions (wire dropped on empty canvas) | Data type symbols at the ports |
|---|---|---|
| ![Editor in light colour mode](docs/images/editor-light.png) | ![Node suggestions](docs/images/wire-suggestions.png) | ![Port data type symbols](docs/images/port-types.png) |

| Action | How |
|---|---|
| Add a node | ribbon at the top (click = centre of view, drag = at position, search box on the right, Ctrl+F), double-click or right-click on empty canvas, Ctrl+Space |
| Quick operator | in the node search type an operator and a number: `-5` = *Subtract* with B = 5 (input B is named "5"); also `+ * / ^ %` and `< > <= >= = !=` (*Compare*) |
| Node suggestions | drop a wire on empty canvas: list of nodes that fit the port, most used first (counted in `user-settings.json`, `NodeUsage`); type to search, Enter = add and connect |
| Node help | hover the node header, a ribbon button or a port: description, required inputs, types, defaults |
| Connect | drag port to port (Shift = add, Ctrl = disconnect); compatible ports light up green (fits), yellow (depends on value, e.g. text → number) or red (does not fit) |
| Delete a wire | click the wire, Del |
| Pan / zoom | middle/right drag or Space+drag / mouse wheel; zooming out hides texts and enlarges group titles |
| Edit | Ctrl+C/V/D, Del, Ctrl+Z/Y, Ctrl+A, F5 = recompute everything |
| Port options | right-click: modifiers, stored values, *Store current data as value*, *Wires* (normal/faint/hidden), disconnect; tooltip shows data |
| Node options | right-click: rename (F2), matching, enable/disable (Ctrl+E), preview (Ctrl+H), inputs +/−, size *Full/Compact/Symbol only* (also double-click on the node symbol), host options |
| Slider value | double-click the slider; values outside min/max extend the range, decimals are taken over |
| Remote connections | right-click a node or output → **Make remote connection**: replaces the wires by a *Remote Sender* and one *Remote Receiver* per target (manually: *Params › Remote*); same name = connected; selecting one shows dashed lines to all partners |
| Groups | select nodes → Ctrl+G; drag the title = move, double-click = rename, right-click = colour, add nodes, ungroup |
| Direct values | *Params › Primitive/Geometry* (Number, Integer, Text, Point, Vector, Domain): text field in the node, one value per line, Ctrl+Enter; Boolean as a check box |
| Text Box | resize with the grip bottom right, double-click to edit |
| Align | select several nodes → right-click or *Edit › Align* (Alt+arrows, Alt+H, Alt+V); nodes snap to edges/centres of others while moving (Alt = free) |
| 3D preview | F9: wireframe of all points/lines/polylines and parts (also with Run off); left drag = orbit, right/middle = pan, wheel = zoom, double-click = zoom all; views 3D/Top/Bottom/Front/Back/Left/Right; selection highlighted |
| Side panes | 3D preview and info panel can be undocked into own windows (⧉) and docked left or right (⇄) |
| Appearance | *View → Appearance → Colour mode* (dark, light, custom colours for canvas, nodes and ribbon), *View → Appearance → UI sizes* (node size, ribbon and header text/icon size) |

Required inputs: filled port and `*`; if one is missing it is red and the node footer shows "Needs: …". Optional inputs:
hollow port, italic. Port colours: white = item, blue = list, orange = tree; dashed wire = several branches. Header
orange/red = warning/error (tooltip on the header).

## Script nodes (C# and Python)

*Script › Code › C# Script* and *Python Script* run your own code. Both open the same code editor (Ctrl+double-click,
F2 or right-click → *Edit code…*):

- **Ports** on the left: name, type (`object`, `double`, `int`, `bool`, `string`, `Point3`, `Vector3`, `Line3`, `Plane3`,
  `Polyline3`, `Interval` or a full .NET name, e.g. `Tekla.Structures.Model.Beam`), access Item/List/Tree. Wires are
  kept by port name when you change them.
- **Code** on the right with syntax highlighting: inputs are variables, outputs are assigned (`result = a + b`).
  Print → output *Log*, `Warn(...)`/`Error(...)` flag the node.
- **Check (F5)** lists errors with line numbers (double-click jumps there); *Apply* runs the node, *OK* (Ctrl+Enter)
  applies and closes. Every *Apply* is one undo step.
- **Security:** scripts run with full rights. When opening a file with scripts Parametrus asks first; with "No" they stay
  blocked (right-click → *Allow this script to run*).

| | C# Script | Python Script |
|---|---|---|
| Engine | Roslyn, latest C# version, compiled to .NET | IronPython 3.4, embedded (no Python installation) |
| Output to Log | `Print(...)` | `print(...)` |
| List / Tree input | `List<T>` / `DataTree` | Python list / `DataTree` |
| Extra code | `using` lines at the top; methods/classes below `// ---- members ----` | `import`, `def`, `class` anywhere |
| Speed | fast (compiled) | slower, fine for small to medium data |
| Limits | – | Python 3.4 syntax (no f-strings), no numpy, standard library not shipped (see below) |

Both work without a connected host program and on Windows and Linux.

### C# details

- Typed code with the full .NET and host API (e.g. Tekla Open API); errors are found by the compiler before the run.
- **Editing the stair tower:** right-click *Stair Tower Layout* → *Open as editable C# script…* replaces the node by a
  script node with the same code, ports, values and wires.

### Python details

- `Iteration` is the run index. Inputs are converted to the port type first. A list of lists assigned to a Tree
  output becomes one branch per sub-list. `Point3`, `Vector3`, `Line3`, `Plane3`, `Polyline3`, `Interval`, `DataTree`,
  `DataPath` need no import; .NET via `import System` / `import clr`.
- **Modules:** only the modules built into IronPython work out of the box (`math`, `cmath`, `re`, `time`, `itertools`,
  `sys`, …). The pure-Python standard library (`json`, `random`, `datetime`, `collections`, `functools`, …; PSF
  licence) is not shipped: point the environment variable `PARAMETRUS_PYTHONPATH` to its `Lib` folder (e.g. from the
  IronPython 3.4 release) or put modules into a folder `python-lib` next to the Parametrus executable. For .NET equivalents
  use `import System` (e.g. `System.Random`). C extensions such as numpy do not work.

## Custom nodes (no code)

1. Select nodes → right-click → **Create custom node from selection…** (Ctrl+Shift+G).
2. Enter name, ribbon tab (default "Custom"), group, symbol (1–3 characters) and description.
3. Wires leaving/entering the selection become outputs/inputs; the selection is replaced by the new node.

| Topic | Behaviour |
|---|---|
| Location | `%AppData%\Parametrus\Components\*.prmtrsc` (`~/.config/Parametrus/Components` on Linux); more folders (e.g. a company share) in the settings |
| Portability | used definitions are embedded in every `.prmtrs` file, so it opens without the library |
| Single node as preset | select **one** node → *Create custom node…*: stores exactly this node with all settings as a ★ entry in the *Custom* tab |
| Edit | Ctrl+double-click or right-click → *Edit custom node…* with live preview; *Save & update* updates all instances in the open file (wires kept by port name) |
| Ports | *Params › Component › Component Input / Output*; label = port name, order = top to bottom; an input with a *Default* value (or state `optional`) is optional |
| Remote | Remote Receivers inside a custom node also find senders in the surrounding file |
| Model objects | belong to the instance, not the definition; deleting the instance deletes its objects |
| Unpack | right-click → *Unpack* replaces the instance by its content |
| Export / delete | right-click the ribbon button: *Export…* (.prmtrsc), *Delete from library…*, *Open containing folder* |
| Versions | `revision` in the definition; on load the newer revision wins (library vs. embedded) |

## Own nodes (C#)

```csharp
[Node("my.offsetpoints", "Offset Points", "My Tools", "Geometry", Description = "...")]
public sealed class OffsetPointsNode : Node
{
    protected override void DefinePorts()
    {
        AddInput<Point3>("Points", "P", "Points", Access.List);
        AddInput<double>("Distance", "D", "Offset", Access.Item, 100.0);
        AddOutput<Point3>("Result", "R", "Moved points", Access.List);
    }

    protected override void Solve(SolveAccess da)
    {
        var d = da.Get<double>(1);
        da.SetList(0, da.GetList<Point3>(0).Select(p => new Point3(p.X, p.Y, p.Z + d)));
    }
}
```

`Get<T>` skips the iteration with a warning when a required input is missing. For Tekla objects with tracking, derive
from `TeklaBakeNode<T>` and implement only `DefineInputs()` + `Build()`. Put the compiled DLL into `plugins/`.

## Importing and exporting .gh definitions

In Parametrus: *File → Import .gh file…* (Ctrl+I) converts the file and opens it as a new, unsaved graph (report optionally
next to the .gh file). A .gh path as start argument imports as well. The imported part nodes (Beam From Line, Part
Attributes, Position Settings) exist in all hosts, so the file also runs with FreeCAD and Blender.

**Windows without Python:** run `tools/ghimport/GhImport.App/bin/Release/net48/gh2parametrus.exe` (built with the solution).
It asks for the .gh file, converts it, asks where to save the .prmtrs file and offers to save the import report next to
it. Without dialogs: `gh2parametrus.exe file.gh file.prmtrs [--report report.md]`. The C# port (`GhImport.Lib`) produces the
same file as the Python script (checked byte for byte); change the mapping in both.

`python3 tools/ghimport/gh2parametrus.py file.gh file.prmtrs --report report.md` reads the binary format with its own parser
and builds a Parametrus graph: clusters become embedded custom nodes; remote senders/receivers, groups, panels, sliders,
value lists and path mappers are taken over; input/output flags become port modifiers. Functions
without a Parametrus counterpart become `Placeholder` nodes (ports and wires stay, warning "not available"). Tekla beams
become `Beam From Line` with **Run = on** (default, as in the original), so the beams appear in the open model as soon
as the graph solves. Customer files and generated graphs do not belong in the repository.

*File → Export as .gh file…* (Ctrl+Shift+I) writes the current graph as `.gh` definition (`GhImport.Lib/Exporter.cs`,
optional report next to the file):

- nodes with a counterpart become that object (including plugin objects such as Tekla, TreeSloth, Telepathy, Pufferfish;
  their library entries are written so a missing plugin is named when the file opens); operator chains (`(A − B) − C`)
  become one object with more inputs, the three results of Round share one object;
- custom nodes become clusters with an embedded document (hooks = component inputs/outputs, same port order);
- port modifiers become the flags of the .gh parameters (flatten, graft, simplify, reverse), stored values, wire
  display, disabled (locked) and preview (hidden) are kept, groups keep name, colour and members;
- nodes without counterpart become a placeholder cluster with the same ports; a panel inside names the node. Importing
  the file again turns the placeholder back into the original node (type, state, ports, wires).

Which object types and port names the export writes comes from `GhImport.Lib/GhCatalog.cs`, generated from real .gh
files with `python3 tools/ghimport/gen_catalog.py out.cs file.gh …` (type ids and port names only). Import → export →
import of a real file gives the same graph (tested in `GhExportTests`).

## Status

- Core, standard nodes, serialization: 81 tests; editor: 21 headless UI tests; FreeCAD and Blender: integration tests.
- Not included yet: reinforcement (rebar), polygon cuts, drawing lines/symbols, undo for slider moves.

## Formerly "Nodus"

The program was called **Nodus** until December 2026. What changed and what still works:

| | before | now |
|---|---|---|
| Project file | `.nodus` | `.prmtrs` |
| Custom node file | `.nodusc` | `.prmtrsc` |
| Settings folder | `%AppData%\Nodus` | `%AppData%\Parametrus` (the old folder is copied once at the first start and left untouched) |
| Command line tools | `nodus-cli`, `nodus-mcp` | `parametrus-cli`, `parametrus-mcp` |
| Environment variables | `NODUS_*` | `PARAMETRUS_*` (the old names are still read) |
| FreeCAD / Blender addon | `NodusBridge` / `nodus_bridge` | `ParametrusBridge` / `parametrus_bridge` (the old addon folder is removed when the new one is installed) |

Old `.nodus` and `.nodusc` files (and the old format names `nodus-graph` / `nodus-component` inside them) are still opened; new
files are written with the new names. The properties that the bridges store on FreeCAD and Blender objects (`NodusShareKey`,
`NodusKey`, `NodusProfile`, `nodus_kind` ...) keep their names so that models made before the rename are still recognised.

## Legal notes

- Own implementation; no code, names, icons or UI elements from Grasshopper/McNeel or Trimble products. The feature set
  follows common visual-programming and Tekla API workflows.
- Tekla Open API: the DLLs of the local installation are referenced (NuGet only as a compile fallback) and never
  redistributed. Using the Tekla nodes requires a licensed Tekla Structures installation.
- Third-party libraries: Avalonia, AvaloniaEdit/AvalonEdit, Roslyn (Microsoft.CodeAnalysis), System.Text.Json,
  Microsoft.NETFramework.ReferenceAssemblies (build only) under MIT; xUnit (tests only) under Apache-2.0.
- Tekla, Tekla Structures and Trimble are trademarks of Trimble Inc.; Grasshopper and Rhino are trademarks of Robert
  McNeel & Associates; FreeCAD and Blender are trademarks of their respective owners. These names are used only to
  describe compatibility and import. Parametrus is an independent project, not affiliated with, endorsed or sponsored by
  these companies.

## Acknowledgements

Parametrus is developed by Lukas Wieser with the support of Claude, an AI assistant by Anthropic. XAML hot reload in Debug
builds uses [HotAvalonia](https://github.com/Kira-NT/HotAvalonia) (MIT).

## License

Copyright (c) 2026 Lukas Wieser.

Parametrus is licensed under the [Mozilla Public License 2.0](LICENSE) (SPDX: `MPL-2.0`). In short: you may use, modify and
distribute Parametrus freely, also commercially. Modified Parametrus files must stay available under the MPL-2.0 when you
distribute them; your own files, node libraries and plugins that merely use Parametrus may be under any license, including
proprietary ones. The MPL-2.0 is compatible with the GPL/LGPL (section 3.3, e.g. for the Blender add-on).

Contributions are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md). Before your first pull request is merged you sign
the [Contributor License Agreement](CLA.md) once (a license to the maintainer including the right to relicense; no
transfer of copyright).
