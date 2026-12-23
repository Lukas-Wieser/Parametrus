# Parametrus

**Build steel structures from a graph instead of clicking them one by one.** Parametrus is a visual programming editor for
structural modelling. Connect nodes, move a slider, and the model in **Tekla Structures**, **FreeCAD** or **Blender**
follows.

![The Parametrus editor: four sliders drive the nodes of a carport, with a 3D preview and the data of the selected node on the right](docs/images/editor-carport.png)

*Four sliders, 15 nodes, one carport: [`examples/carport.prmtrs`](examples/carport.prmtrs). The model it creates is in
the first picture below.*

| Carport from the graph above, in Blender | Stair tower in FreeCAD | Stair tower in DetailCraft (prototype, without bolts) |
|---|---|---|
| ![Carport in Blender](docs/images/carport-blender.png) | ![Stair tower in FreeCAD](docs/images/stair-tower-freecad.png) | ![Stair tower in DetailCraft](docs/images/stair-tower-detailcraft.png) |

## What it does

- **Parametric models that stay live.** Solve again and the existing beams, plates and bolts are updated, not inserted twice.
- **One graph, several programs.** The same `.prmtrs` file runs in Tekla Structures, FreeCAD and Blender, also at the same time.
- **More than 200 nodes** for math, lists, data trees, geometry and model objects, plus drawings in Tekla. See the
  [node catalogue](docs/NODES.md).
- **Your own building blocks.** Turn a selection into a custom node without code, write C# or Python in a node, or load a
  plugin DLL.
- **Ready for AI agents.** An MCP server and a headless checker let an assistant build and test graphs with you.
- **Windows and Linux**, open source under MPL-2.0. `.gh` definitions can be imported and exported (not fully supported yet).

## Why a graph instead of a plain CAD MCP server?

A plain MCP server for a CAD program lets an AI call the program's functions one by one. With Parametrus the AI builds a
node graph, and the graph builds the model.

- **You keep the logic, not just the result.** Open the file, change a parameter and solve again, without any AI.
- **Changes update the model.** Objects the graph created before are modified instead of created again.
- **One graph, many parts.** Repetitions and variants are lists in the graph, not one tool call per part.
- **You decide when the model changes.** By default the [MCP tools](docs/AGENT-MCP.md) edit graphs only: the agent previews a
  change first, and a graph that writes into a model is not solved after an agent's change until you press F5.
- **Quick single changes too, if you allow them.** For "set the selected beams to HEA240" the agent can change the model
  directly. This is off by default, asks once per request (or never, in YOLO mode), and leaves parts made by a graph alone.
- **Testable without a CAD program.** The agent can validate the graph and check the computed values first.
- **Reversible.** Undo in the editor, and a version history for saved graphs.

## Quick start

You need the [.NET SDK 8](https://dotnet.microsoft.com/download/dotnet/8.0) and at least one host program.

```bash
git clone https://github.com/Lukas-Wieser/Parametrus.git
cd Parametrus
dotnet build src/Parametrus -c Release
```

```bash
# Windows, all hosts including Tekla
src\Parametrus\bin\Release\net48\Parametrus.exe examples\carport.prmtrs
# Linux, or Windows without Tekla
src/Parametrus/bin/Release/net8.0/Parametrus examples/carport.prmtrs
```

Choose the host program in the start window (or pass `--host tekla`, `freecad` or `blender`). The add-ons for FreeCAD and
Blender are installed automatically; restart FreeCAD once afterwards.

Windows packages are on the [releases page](https://github.com/Lukas-Wieser/Parametrus/releases). v0.4.2 and older still
carry the former name *Nodus*.

**With an AI agent:** *AI agent → Connect AI agent (MCP)…* connects Claude Desktop, Claude Code, Cursor, LM Studio or
Windsurf. Any other MCP client works too, see [AGENT-MCP.md](docs/AGENT-MCP.md).

## Host programs

| Host | Works on | What you get |
|---|---|---|
| Tekla Structures | Windows | Parts, bolts, welds, components, attributes, grids and drawings |
| FreeCAD 1.0+ | Windows, Linux | Parts with IFC data, solids, bolts (with [AET4FreeCAD](https://github.com/Lukas-Wieser/AET4FreeCAD)) |
| Blender | Windows, Linux | Parts and solids as meshes, materials |
| DetailCraft (prototype) | Windows, Linux | Members and plates only |

Setup, steel sections and placement rules: [docs/HOSTS.md](docs/HOSTS.md).

## Documentation

| Topic | What is in it |
|---|---|
| [Installation, updates, Linux](docs/INSTALL.md) | Installer, update check, Linux package, changes since *Nodus* |
| [Host programs](docs/HOSTS.md) | Setup of each host, several hosts at once, IFC, steel sections |
| [Working in the editor](docs/EDITOR.md) | Shortcuts, data trees, live objects, custom nodes |
| [Scripts and own nodes](docs/SCRIPTING.md) | C# and Python nodes, plugin DLLs |
| [Node catalogue](docs/NODES.md) | All nodes by category |
| [.gh import and export](docs/GH-FILES.md) | What is converted and how |
| [MCP server](docs/AGENT-MCP.md), [file format for agents](AGENTS.md) | Connecting an AI agent, writing `.prmtrs` files |
| [Building](docs/BUILD.md) | Build, tests, Tekla versions, repository layout |

## Support the project

If this project is useful to you, you can support its development:
[Buy me a coffee](https://buymeacoffee.com/lukas.wieser)

<a href="https://buymeacoffee.com/lukas.wieser"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me a Coffee: support this project" height="48"></a>

## Status

Parametrus is in active development. Not included yet: reinforcement (rebar), polygon cuts, drawing lines and symbols,
undo for slider moves. Part placement is tested in FreeCAD and Blender; the comparison with Tekla is still open.

## Contributing and license

Copyright (c) 2026 Lukas Wieser. Licensed under the [Mozilla Public License 2.0](LICENSE): use, change and distribute
Parametrus freely, also commercially. Changed Parametrus files stay under the MPL-2.0 when you distribute them; your own
nodes and plugins may use any license.

Contributions are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md). You sign the [Contributor License Agreement](CLA.md)
once before your first pull request is merged.

Developed by Lukas Wieser with the support of Claude, an AI assistant by Anthropic.

<sub>Independent project, not affiliated with, endorsed or sponsored by the companies named here. Tekla, Tekla Structures
and Trimble are trademarks of Trimble Inc.; Grasshopper and Rhino are trademarks of Robert McNeel & Associates; FreeCAD and
Blender are trademarks of their respective owners. The names only describe compatibility. The Tekla nodes need a licensed
Tekla Structures installation; Tekla DLLs are never redistributed. More in the [legal notes](docs/LEGAL.md).</sub>
