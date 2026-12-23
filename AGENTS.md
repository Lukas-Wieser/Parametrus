# AGENTS.md – writing Parametrus files with an AI agent

This file is for AI agents (and people) that create or edit Parametrus graphs (`.prmtrs`) as text, without the editor.
It describes the file format, the data model and the tools that check a file. The catalogue and the examples are
checked by tests (`tests/Parametrus.Cli.Tests`).

**Workflow**

1. Find the nodes you need: `parametrus-cli list <text>` and `parametrus-cli describe <node-id>`, or search
   [`docs/node-catalog.json`](docs/node-catalog.json) (all nodes with exact port names, types, defaults and state keys).
2. Start from an example in [`examples/agents/`](examples/agents/) (smallest first).
3. Write the file.
4. Check it: `parametrus-cli validate my.prmtrs --solve --print`. Fix every `error` and `warning`, then check again.
   `--print` shows what every node computes, so you can verify the numbers, not only the structure.

Never guess node ids or port names: a wrong name is not fatal for the editor (it keeps unknown nodes as inactive
placeholders and drops broken wires), so mistakes stay invisible until someone opens the file. The validator reports them.

## parametrus-cli

Headless tool in `src/Parametrus.Cli` (.NET 8, no CAD program needed, Windows and Linux).

```bash
# once: .NET SDK 8 (Ubuntu: apt-get update && apt-get install dotnet-sdk-8.0)
dotnet build src/Parametrus.Cli
alias parametrus-cli="dotnet $PWD/src/Parametrus.Cli/bin/Debug/net8.0/parametrus-cli.dll"
# or without the build step: dotnet run --project src/Parametrus.Cli -- <command>
```

| Command | Purpose |
|---|---|
| `validate <file>... [--host tekla\|freecad\|blender] [--solve] [--print] [--strict] [--json] [--no-scripts]` | Check files. Exit code 0 = no errors, 1 = errors (with `--strict` also warnings), 2 = usage. |
| `list [text] [--host h]` | One line per node: `id  Name  (inputs, required ones with *) -> (outputs)` |
| `describe <node-id>` | One node as JSON: ports with index, type, value tag, default; state keys with defaults |
| `catalog [-o file]` | All nodes as JSON (`docs/node-catalog.json`) |

`validate` checks: JSON syntax, required fields, GUIDs, unknown/old node ids (with suggestions), input names, value tags
and number formats, state keys and value types, wire ends and port indices, cycles, type compatibility of wires,
required inputs without data, custom node definitions, and compiles C# / Python script code. `--host` reports nodes
that do not exist in that host program. `--solve` solves the graph without a host program: host nodes (Tekla, FreeCAD,
Blender) are switched off, everything else runs and reports its errors and warnings (C#/Python script code **is run**).

## MCP server

Agents with MCP support (Claude Desktop, Claude Code, clients for local models) can use the same checks as tools,
and change graphs with previewed patches and a version history: see [docs/AGENT-MCP.md](docs/AGENT-MCP.md) (`parametrus-mcp`).

## File format

A `.prmtrs` file is UTF-8 JSON (no comments, no trailing commas). Lengths are millimetres, angles degrees
(unless a port description says otherwise), coordinates are global with Z up.

```json
{
  "format": "parametrus-graph",
  "version": 1,
  "meta": { "description": "free text, values must be strings" },
  "nodes": [ ... ],
  "wires": [ ... ],
  "groups": [ ... ],
  "components": [ ... ]
}
```

`format` is required and must be `"parametrus-graph"`; `nodes` and `wires` are arrays (may be empty); `groups` and
`components` are optional.

### Nodes

```json
{ "id": "00000000-0000-0000-0000-000000000002", "type": "std.math.formula", "x": 300, "y": 0, "label": "Depth",
  "inputs": [
    { "name": "Expression", "data": { "{0}": [ { "t": "str", "v": "x / 20" } ] } },
    { "name": "x" },
    { "name": "y" }
  ] }
```

| Key | Required | Meaning |
|---|---|---|
| `id` | yes | GUID string, unique in the graph. Readable ids such as `00000000-0000-0000-0000-00000000000a` are fine. |
| `type` | yes | Node id from the catalogue (`std.math.add`, `tekla.model.beam`, ...) or the id of an embedded custom node. |
| `x`, `y` | yes | Canvas position (numbers). Lay out left to right, about 250–300 apart; y grows downwards. |
| `label` | no | Display name. Required for Component Input/Output (it is the port name). |
| `inputs` | no | Input settings and stored values, see below. Missing inputs keep their defaults. |
| `outputs` | no | Output settings (`name`, `label`, `modifier`, `expression`), matched by position. |
| `state` | no | Node specific settings. **All values are strings** (`"4"`, not `4`). Keys: `state` in the catalogue. |
| `inputCount` | no | Number of inputs of nodes with `variableInputs` in the catalogue (e.g. Formula: x, y, z, ...). |
| `lacing` | no | `RepeatLast` (default), `Truncate` or `AllCombinations`, see *Matching*. |
| `enabled`, `preview` | no | `false` switches the node / its 3D preview off. |
| `collapse` | no | Display size 0 (full), 1 (compact), 2 (symbol). |
| `color`, `previewColor` | no | `"#RRGGBB"` |

Do not write `state.objects` (ids of model objects a host node created) or `preset`; the editor maintains them.

### Inputs and stored values

Inputs are matched **by name** (`name` = the port name from the catalogue, case sensitive). List only the inputs you
set; order does not matter. An input without `data` keeps the node's default value. A wire into an input replaces its
stored value.

```json
{ "name": "Profile", "data": { "{0}": [ { "t": "str", "v": "HEB300" } ] } }
{ "name": "Base",    "data": { "{0}": [ { "t": "pt", "v": "0;0;0" }, { "t": "pt", "v": "6000;0;0" } ] } }
{ "name": "Y", "modifier": "Separate" }
{ "name": "Index", "expression": "x - 1" }
```

`data` is a data tree: path → list of typed values. One value or one list = path `"{0}"`. Every value is
`{"t": tag, "v": text}`; `null` is an empty item.

| Tag | Value text | Example |
|---|---|---|
| `num` | number, `.` as decimal separator, no thousands separator | `"2.5"`, `"-1E-05"` |
| `int` | integer | `"3"` |
| `bool` | `"1"` or `"0"` | `"1"` |
| `str` | text (also for enum ports: one of `values` in the catalogue, e.g. `"MIDDLE"`) | `"S355JR"` |
| `pt` | point `x;y;z` | `"6000;0;4500"` |
| `vec` | vector `x;y;z` | `"0;0;1"` |
| `iv` | domain `min;max` | `"0;10"` |
| `line` | line `x1;y1;z1;x2;y2;z2` | `"0;0;0;6000;0;0"` |
| `pln` | plane `origin;x axis;y axis` (9 numbers) | `"0;0;0;1;0;0;0;1;0"` |

`"2,5"` is not 2.5 (it would be read as 25); the validator rejects it. Polylines cannot be stored; build them with
`std.geo.polyline`.

Port options (inputs and outputs):

- `modifier`: `Collapse` (all items into one list), `Separate` (every item its own branch), `Compact` (remove shared
  path levels), `Reverse` (reverse every list); combine with a comma: `"Collapse, Reverse"`.
- `expression`: formula applied to every number with variable `x`, e.g. `"x * 1000"`.
- `label`: display name of the port; `wires` (inputs only): `normal`, `faint`, `hidden`.

### Wires

```json
{ "from": "<node id>", "output": 0, "to": "<node id>", "input": 1 }
```

`output` and `input` are **port indices** (0 = first port, as `index` in the catalogue), not names. Count the node's
real inputs: for `tekla.model.beam` `Profile` is input 2 even if the file lists only some inputs. Several wires into one
input merge their data (in wire order). Cycles are not allowed. Remote Sender/Receiver (`core.remote.*`, same `key` in
`state`) pass data without a wire.

### Groups

```json
{ "id": "<guid>", "name": "Columns", "color": "#5B8DEF", "members": [ "<node id>", "..." ] }
```

### Custom nodes (components)

A custom node is a graph with `core.component.input` / `core.component.output` nodes. Its definition travels in
`components`; nodes use its `id` as `type`. Ports: the Component Input/Output nodes ordered by `y` (then `x`),
named by their `label`. A Component Input's `Default` input value is used when the port is not connected (the port is
then optional). See `examples/agents/05-custom-node.prmtrs`.

```json
"components": [ {
  "format": "parametrus-component", "id": "custom.beam-depth.a1b2c3", "name": "Beam Depth",
  "category": "Custom", "subcategory": "", "description": "", "keywords": "", "symbol": "BD",
  "revision": 1, "kind": "component",
  "graph": { "format": "parametrus-graph", "version": 1, "nodes": [ ... ], "wires": [ ... ] }
} ]
```

Ids: `custom.<name>.<6 hex chars>`. Raise `revision` when you change a definition that may already be installed.
Wires to an instance use the port indices of the component's inputs/outputs (top to bottom).

### Script nodes (C# and Python)

`script.csharp` and `script.python` get their ports from `state`. `state.inputs` / `state.outputs` are JSON arrays
**stored as one string**; `state.code` is the code. The node always has an extra last output `Log`.

```json
{ "id": "...", "type": "script.csharp", "x": 0, "y": 0,
  "inputs": [ { "name": "count", "data": { "{0}": [ { "t": "int", "v": "5" } ] } } ],
  "state": {
    "code": "var l = new List<Point3>();\nfor (int i = 0; i < count; i++) l.Add(new Point3(i * 1000, 0, 0));\npoints = l;\nPrint(\"done\");\n",
    "inputs": "[{\"name\":\"count\",\"type\":\"int\",\"access\":\"Item\"}]",
    "outputs": "[{\"name\":\"points\",\"type\":\"object\",\"access\":\"List\"}]"
  } }
```

- Types: `object`, `double`, `int`, `bool`, `string`, `Point3`, `Vector3`, `Line3`, `Plane3`, `Polyline3`, `Interval`.
- Access: `Item` (one value per run), `List` (`List<T>`), `Tree` (`DataTree`).
- C#: inputs are variables, outputs are assigned (`points = ...;`), `Print()`, `Warn()`, `Error()`; `using` lines at the
  top; helper methods below a line `// ---- members ----`. Namespaces `Parametrus.Core.Geometry` and `Parametrus.Core.Data` are
  imported. Python (IronPython 3.4): the same with `print()`.
- Port names must be valid identifiers and not `Log`, `Print`, `Warn`, `Error`.
- When a file with scripts is opened, the editor asks the user before running them.

### Host nodes (Tekla, FreeCAD, Blender)

Node ids start with the host: `tekla.*`, `freecad.*`, `blender.*`; only the active host's nodes are loaded. Nodes listed
in `hostGroups` of the catalogue (`sameNodeInOtherHosts` per node: Beam, Column, Poly Beam, Contour Plate, position
pickers, part attributes, get/set attribute, ...) have identical ports in every host and are swapped automatically
on load: write them once (e.g. with the `tekla.*` ids) and the file works in all three programs. Other host nodes
exist only in their host; use `--host` to check.

Nodes that create model objects have a `Run` input (default true) and remember their objects: solving again updates
them instead of creating new ones.

## Data model (how nodes compute)

- Every port carries a **data tree**: branches (paths like `{0}`, `{0;2}`) holding lists of items.
- **Access** of an input (catalogue `access`): `item` = the node runs once per item, `list` = once per branch with the
  whole list, `tree` = once with the whole tree.
- **Matching**: item inputs are paired item by item; the shorter list repeats its last item (`RepeatLast`), or stops at
  the shortest (`Truncate`), or every combination is made (`AllCombinations`). Branches are matched the same way; the
  input with the most branches gives the output paths.
- A list output of a node that runs for several items gets one branch per run (e.g. `{0;0}`, `{0;1}`).
- Typical shaping: `Separate` makes a grid out of two lists (`examples/agents/02-point-grid.prmtrs`), `Collapse`
  flattens a tree into one list, the `std.tree.*` nodes restructure trees.
- Text Box (`core.input.textbox`) without a wire outputs its text, one item per line (`state.multiline` `"0"`), or the
  whole text as one item (`"1"`). With a wire it shows the incoming data.
- Values convert where sensible (text "5" → number, number → text, integer ↔ number, bool ↔ number).

## Checklist for generated files

- [ ] Every `type` exists (`parametrus-cli describe <id>`), no old ids.
- [ ] Every input `name` is the exact port name; wires use port **indices**.
- [ ] Values are typed (`{"t": "num", "v": "5"}`), numbers with `.`, all `state` values are strings.
- [ ] Required inputs (`required: true`, `*` in `list`) have a wire or a value.
- [ ] `parametrus-cli validate file.prmtrs --solve --print` shows no errors or warnings, and the printed values are right.

## Working on the code

- Building and tests: see [docs/BUILD.md](docs/BUILD.md). `dotnet test tests/Parametrus.Cli.Tests` checks the catalogue, the
  validator and all examples.
- After adding or changing nodes, regenerate the catalogue (a test fails otherwise):
  `dotnet run --project src/Parametrus.Cli -- catalog -o docs/node-catalog.json`.
- Node ids are stored in files and must never change; renamed ids go to `GraphSerializer.LegacyIds`.
- Names: do not use names, terms, icons or code of other visual programming tools for nodes or UI.
- New `.cs`/`.py` files start with the MPL-2.0 header used in the existing files. Contributions need the CLA (`CLA.md`).
