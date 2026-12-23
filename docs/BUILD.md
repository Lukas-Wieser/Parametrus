# Building Parametrus

Back to the [README](../README.md).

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
├─ examples/                                          carport, portal frame, beam from picked point, stair tower EXC2, host compatibility check
├─ examples/agents/                                   small commented examples of the file format
├─ tools/ghimport/                                    .gh → .prmtrs converter (Python reference + gh2parametrus.exe)
├─ docs/NODES.md                                      node catalogue
├─ docs/node-catalog.json                             node catalogue as JSON (generated: ports, types, defaults, state)
└─ AGENTS.md, llms.txt                                file format and workflow for AI agents
```

The core knows nothing about any host. A host is just a node library loaded via reflection at start-up
(`NodeRegistry.LoadFrom`). More libraries: put a DLL with `[Node]` classes into the `plugins/` folder.
