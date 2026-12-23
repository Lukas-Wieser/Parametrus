# Parametrus MCP server (`parametrus-mcp`)

AI agents that speak the [Model Context Protocol](https://modelcontextprotocol.io) can read, check and change `.prmtrs`
graphs with this server. It is model neutral: any MCP client works (Claude Desktop, Claude Code, and clients for local
models such as LM Studio, Open WebUI, Continue or Cline with Ollama). It runs headless, without a CAD program, and uses the
same checks as `parametrus-cli` (see [AGENTS.md](../AGENTS.md)).

The tools live in `src/Parametrus.Agent` (no protocol, no UI); `src/Parametrus.Mcp` only speaks MCP over stdio. The editor's own
agent panel (later phase) will use the same tools.

## Connect it to your AI program (one click)

- **In Parametrus:** *AI agent > Connect AI agent (MCP)…* lists Claude Desktop, Claude Code, Cursor, LM Studio and Windsurf (found on this
  computer or not), lets you choose the folders the agent may use (a list: *Add folder…* / *Remove*), the apply mode (propose first / write directly), read-only and
  script permission, and connects with *Connect*. The entry `parametrus` is **merged** into the program's settings file (other servers
  and settings stay), the old file is copied to `<file>.parametrus-backup-<time>` first (the last five are kept), and a file that is not
  valid JSON is left untouched. *Remove* takes the entry out again. For other programs the dialog shows the JSON entry and the
  Claude Code command to copy. Restart the AI program afterwards.
- **Command line** (same code, also used by the installer): `parametrus-mcp install [--client claude-desktop|claude-desktop-store|claude-code|cursor|lm-studio|windsurf|all-detected] [--root <folder>]... [--apply-mode propose|direct] [--read-only] [--allow-scripts]`,
  `parametrus-mcp uninstall`, `parametrus-mcp status`, `parametrus-mcp config` (prints the JSON entry).
- **Release package:** `mcp\parametrus-mcp.exe` (self-contained, no .NET runtime needed). The Windows installer has an unchecked
  task "Connect Claude Desktop to Parametrus" (a page asks for the folders, one per line, default Documents; propose mode) and removes the entry when Parametrus is uninstalled.
- Config files: Claude Desktop `%APPDATA%\Claude\claude_desktop_config.json` (Store version: the package folder; newer versions: `%LOCALAPPDATA%\Claude-Data\claude_*\claude_desktop_config.json`, client `claude-desktop-store`),
  Claude Code `~/.claude.json` (user scope), Cursor `~/.cursor/mcp.json`, LM Studio `~/.lmstudio/mcp.json`,
  Windsurf `~/.codeium/windsurf/mcp_config.json`.

## Built from source

"Connect AI agent" never points a client into the build folder. It starts the freshly built server once (handshake and one tool
call) and only then copies it to `%LocalAppData%\Parametrus\mcp-server`; the clients start that copy. A failed or half-finished
build or a branch switch leaves the last working copy in place. The editor refreshes the copy at each start (when a client is
connected), so after changing the server: build, start the editor, restart the AI program. "Connect automatically" only repairs
entries whose server can no longer start; to move an entry to the copy, use *Update* in the dialog. The status bar tooltip names
the reason when the server cannot start.

## Start

```bash
dotnet build src/Parametrus.Mcp
dotnet src/Parametrus.Mcp/bin/Debug/net8.0/parametrus-mcp.dll --root /path/to/my/graphs
```

Claude Desktop (`claude_desktop_config.json`):

```json
{ "mcpServers": { "parametrus": { "command": "dotnet",
  "args": ["/path/to/parametrus-mcp.dll", "--root", "C:\\Users\\me\\Projekte\\Graphs"] } } }
```

| Option | Meaning |
|---|---|
| `--root <folder>` | Folder whose `.prmtrs` files may be read and written. **Repeat it for every folder** you share (default: current folder). Nothing outside is reachable, except the project open in the editor (see Live access). |
| `--no-live` | Do not use the project open in a running editor. |
| `--file <graph.prmtrs>` | Graph used when a tool call gives no `file`. |
| `--apply-mode propose` (default) | `graph_patch` writes only after a preview: preview returns diff, validation and a proposal token; writing needs that token and the same operations. The user sees the diff in the client's tool-call confirmation. |
| `--apply-mode direct` | `graph_patch` with `apply=true` writes at once. |
| `--read-only` | No tool changes files. |
| `--allow-scripts` | Allow solving graphs with C#/Python script nodes (`node_output`, `graph_validate solve`). Off by default: their code would run inside the server. |

Whether an agent may apply changes directly is the user's choice (`--apply-mode`); in both modes a version of the file
is saved before every change.

## Context prompt

On `initialize` the server sends an `instructions` text (clients put it into the model's prompt): role ("you are working in Parametrus"),
units, the workflow (docs_read → graph_get → catalog → patch preview/apply → validate + node_output), the active apply mode,
the allowed folders and the default file, and what is not available (baking, script solving). The embedded agent will build
its system prompt from the same text plus the open file and node types.

## Tools

| Tool | Purpose |
|---|---|
| `docs_read` | The file format and data model reference (AGENTS.md). |
| `catalog_search`, `node_describe` | Find nodes; exact ports, types, defaults, enum values, state keys. |
| `graph_get` | Nodes (values, state, port lists) and wires as `id[0:Name] -> id[1:Name]`; paged, or only chosen nodes. |
| `graph_image` | Picture of the graph, see *Layout and picture*. |
| `graph_validate` | Like `parametrus-cli validate` (`solve`, `host`, `check_scripts`). |
| `node_output` | Solve without CAD program and show what nodes compute. |
| `graph_new` | Create an empty graph file. |
| `graph_patch` | Change a graph with small operations; see below. |
| `history_list`, `history_diff`, `history_restore` | Versions of the file, differences, take a change back. |

Solving for the agent (`node_output`, `graph_validate solve`) is a normal solve on a **separate copy** of the file with every
node that talks to a host program switched off, also inside custom nodes (Tekla/FreeCAD/Blender nodes, bake and Get Property nodes, unknown nodes).
All pure computation runs, so the agent can look at intermediate values; nothing is created in a model and no bridge is
contacted. Editing a graph (`graph_patch`) never solves at all.

Bake / writing into Tekla, FreeCAD or Blender is deliberately **not** an agent tool: host nodes are switched off when the
server solves, and creating model objects stays a button press by the user in the editor.

Patches that add or change script code (C#/Python nodes) come back with `script_warning` / `script_review_required`: the agent has to
show the code to the user; scripts run with the user's rights inside Parametrus.

### `graph_patch`

```json
{ "file": "portal.prmtrs", "reason": "add a slider for the span", "ops": [
  { "op": "add_node", "id": "s", "type": "core.input.slider", "label": "Span", "x": 0, "y": 0,
    "state": { "min": "1000", "max": "20000", "decimals": "0", "value": "6000" } },
  { "op": "add_node", "id": "f", "type": "std.math.formula", "label": "Depth", "inputs": { "Expression": "x / 20" } },
  { "op": "connect", "from": "s", "output": "Value", "to": "f", "input": "x" }
] }
```

Operations: `add_node`, `remove_node`, `set_node`, `set_input`, `set_state`, `connect`, `disconnect`, `add_group`,
`set_group`, `remove_group`, `arrange`. Nodes are addressed by id, by an alias from an earlier `add_node`, or by a unique label; ports by name
or index. Values: `5`, `"text"`, `true`, `[1,2,3]`, `[[1,2],[3]]` (branches), `"pt:0;0;0"` (typed: `pt vec iv line pln num int bool`).
A patch is all-or-nothing, runs on a copy, and is checked with the validator; a patch that adds errors is not written
unless `allow_errors` is set. The result contains the diff, the validation, the ids of new nodes and, after writing,
`undo_to` (version id for `history_restore`).

## Layout and picture

For tidying a graph the agent needs to know how big things are and how they look:

- `graph_get` gives `x`, `y`, `w`, `h` of every node, the frame of every group and a `layout` report: node overlaps, wires
  running backwards, overlapping groups. With a running editor the sizes are the real ones (also for files that are not open),
  without one they are estimated.
- The `graph_patch` operation `arrange` (`{group? | nodes?, gap_x?, gap_y?, aspect?}`) places the nodes in columns along the wires, keeps
  every group together and removes overlaps. Tall columns are spread over several ones so the drawing has about the shape of a
  screen (`aspect` = width / height, default 1.7). It is normally the last operation after `add_group` and labels; preview, diff, Undo
  and version history work as for every patch.
- `graph_image` (needs a running editor with live access) returns a PNG of the graph as the editor draws it, with number tags
  that the legend maps to the nodes; `group` / `nodes` zoom in, `proposal` shows a patch before it is applied. The user's view
  is not touched.

## Version history

Every save in the editor and every change by an agent stores a gzip snapshot (identical content is skipped):

- Folder `<file>.prmtrs-history` next to the graph (`*.prmtrs-history/` is in `.gitignore`), or - if the environment variable
  `PARAMETRUS_HISTORY_DIR` is set - a sub folder of that central folder.
- Kept: the last 50 versions and everything younger than 30 days; pinned versions and the newest one are never removed.
- Restoring writes an old version as a new one; the state before is kept as a version, so a restore can be undone.
- Code: `Parametrus.Core.Serialization.GraphHistory` (also used by the editor's Save).

## Live access to the open project

While the editor runs it offers the open project to the MCP server on a local named pipe (`parametrus-editor-<pid>-<n>`, only on this
computer). The pipe name and a secret token are in `%AppData%\Parametrus\editor\<pid>-<n>.json`; requests without the token are refused.

- Tool `editor_info` says whether an editor with live access runs, and which file is open (and whether it has unsaved changes).
- Tools **without `file`** (or `file: "live"`) work on that open project: `graph_get`, `graph_validate`, `node_output` and `history_diff` read the
  state in the editor (including unsaved changes); `graph_patch` / `history_restore` replace the graph in the editor. The change is one
  step of the editor's undo (Ctrl+Z), view and selection stay, the document is marked as changed - the user saves it.
  A graph that was saved before also gets versions (before / after the agent's change) in its history; the file itself is not written.
- Apply mode, read-only and the proposal token work as for files. The editor refuses a change when the graph was changed in the editor
  after the agent read it (the agent reads again).
- The editor decides about solving (setting *Solve after a change by the agent*): never when the graph writes to Tekla/FreeCAD/Blender
  (Run on) - the user presses F5. Script nodes the agent added or changed are blocked until the user allows them (right click).
- The user switches live access off in AI agent > Connect AI agent ("The agent may work on the project open in this editor").
- The open project is reachable even when it lies outside the shared folders; other files only inside them.

Not in this step: version dialog in the editor, selection / errors / preview state of the open editor, the editor's own chat panel.
