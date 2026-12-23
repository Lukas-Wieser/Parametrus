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
  Claude Code command to copy. Folders, apply mode, read-only and script permission are written into the program's entry: after
  changing one, click *Update* and restart the AI program (Parametrus needs no restart). What takes effect at once (open project,
  solving, changes in the model) is in the menu *AI agent*.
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
| `--apply-mode direct` | `graph_patch` writes at once. |
| `--read-only` | No tool changes files. |
| `--allow-scripts` | Allow solving graphs with C#/Python script nodes (`node_output`, `graph_validate solve`). Off by default: their code would run inside the server. |

Whether an agent may apply changes directly is the user's choice (`--apply-mode`); in both modes a version of the file
is saved before every change.

## Context prompt

On `initialize` the server sends an `instructions` text (clients put it into the model's prompt): role ("you are working in Parametrus"),
units, the workflow (docs_read → graph_get → catalog → graph_preview → graph_patch → validate + node_output), the active apply mode,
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
| `graph_preview`, `graph_patch` | Preview and write a change of a graph with small operations; see below. |
| `history_list`, `history_diff`, `history_restore` | Versions of the file, differences, take a change back. |
| `model_get`, `model_select`, `model_preview`, `model_patch`, `model_delete` | Quick single actions on the model in Tekla, FreeCAD or Blender without a graph; off by default, see *Direct model changes*. |

Solving for the agent (`node_output`, `graph_validate solve`) is a normal solve on a **separate copy** of the file with every
node that talks to a host program switched off, also inside custom nodes (Tekla/FreeCAD/Blender nodes, bake and Get Property nodes, unknown nodes).
All pure computation runs, so the agent can look at intermediate values; nothing is created in a model and no bridge is
contacted. Editing a graph (`graph_patch`) never solves at all.

Baking a graph into Tekla, FreeCAD or Blender is deliberately **not** an agent tool: host nodes are switched off when the
server solves, and creating the objects of a graph stays a button press by the user in the editor. Single changes of the model
without a graph are possible when the user allows them (menu *AI agent*).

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
`graph_preview` takes the same `ops` and writes nothing; it returns the diff, the validation and the proposal token for `graph_patch`.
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
- The user switches live access off in the menu *AI agent* ("Agent may work on the open project").
- The open project is reachable even when it lies outside the shared folders; other files only inside them.

Not in this step: version dialog in the editor, selection / errors / preview state of the open editor, the editor's own chat panel.

## Direct model changes

For quick single actions ("set the selected beams to HEA240", "delete these two plates") the agent does not need a graph. The
tools go through the running editor, which is connected to the host program: MCP client → `parametrus-mcp` → named pipe → editor →
Tekla Open API, or the FreeCAD / Blender bridge. DetailCraft is not covered: CadCraft Studio has its own MCP server.

**Setting**: menu *AI agent*, part *In the model (Tekla, FreeCAD, Blender)*. It needs live access.

| Choice | Applies to | Meaning |
|---|---|---|
| Off (default) | all projects | The agent can neither read nor change the model. |
| Ask me, once per request | all projects | A dialog in the editor lists every change. *Allow this request* writes it and covers the follow-up calls (see below), *Only this change* writes just this one. No answer within 120 seconds, Esc or closing the dialog = discarded. |
| Small changes at once | all projects | Deleting anything and changes of more than 20 parts are still confirmed. |
| YOLO: never ask | this project and model | See *Fewer questions*. |

`--read-only` hides `model_preview`, `model_patch` and `model_delete`; reading and selecting follow the setting above.

**Tools**

- `model_get` `{scope: selection | all, ids?, type?, name?, profile?, offset?, limit?, host?}`: parts with id, type, name, profile, material,
  position (mm, global), box, attributes. `from_graph` = made by a graph, `section_fixed` = why profile and material cannot be changed,
  `component` = the Tekla component that made the part (it makes it again when it is updated).
- `model_select` `{ids, host?}`: selects parts in the host program.
- `model_preview` `{ops, approval?, host?}`: the list of changes and a proposal token; writes nothing.
- `model_patch` `{ops, proposal, reason?, approval?, host?}` writes the same `ops`. `model_delete` `{ops, proposal, reason?, host?}` does the same for
  ops with at least one `delete`; the other changes of the request may be in the same call. Written only if the same model is still open and the parts are unchanged since the preview, checked again
  after the confirmation.

| `op` | Fields |
|---|---|
| `set` | `ids`, one or more of `profile`, `material`, `name`, `class` (Tekla) |
| `set_property` | `ids`, `name`, `value` (Tekla UDA, attribute in FreeCAD, custom property in Blender) |
| `create_beam`, `create_column` | `start`, `end`, `profile`, `material?`, `name?`, `class?` |
| `create_plate` | `outline`, `thickness`, `material?`, `name?`, `class?` |
| `delete` | `ids` |

At most 200 parts per call; refused while the editor solves. `host` is needed only when several programs are connected.

### Fewer questions

There are two places that ask: the editor (dialog above) and the AI program itself, before it calls a tool.

**One confirmation per request.** The agent is told to put a whole request into one call. When it needs several, *Allow this request* covers
them: the answer to the call contains an `approval` token that the agent passes on. The editor does not see the conversation, so it cannot check
that a call really belongs to the same request; the approval is limited instead: the same host and model, only the kind of change that was shown
(changing and/or creating parts; parts created under it may be changed), 10 minutes, 500 parts. Deleting is always asked again.
The status bar shows *Request allowed*; a click ends it.

**YOLO mode** (menu *AI agent > YOLO: never ask, this project only…*): the agent changes the project and the model without questions, including deleting and large
changes, and `graph_patch` needs no proposal for the open project.

- Off by default; only the user can switch it on, in the editor. No tool of the agent does it.
- Belongs to the project file together with the model that is open when it is switched on. With another model or project the editor asks as usual.
- The status bar shows *YOLO mode*; one click switches it off, and so does choosing another level in the menu. Switching live access off wins over it.
- Kept in `%AppData%\Parametrus\yolo.json`, not in the project file, so a project from somebody else cannot bring it along. It survives a restart
  when project and model are saved files; otherwise it ends with the editor.
- Unchanged: parts made by a graph are locked, one undo step per call, the log (`allowed_by` = `dialog`, `request`, `direct` or `yolo`), new script code stays
  blocked until the user allows it, and a graph that writes to the model is solved only by the user (F5).

**Questions of the AI program.** Parametrus cannot switch these off, only say which tools are harmless: reading and preview tools are marked
read-only, `model_delete` is marked destructive. In Claude Desktop set the tools to *Always allow* (settings of the connector, tool permissions, or in the question itself).
For `model_delete` Claude may ask every time, also in YOLO mode; a request to delete is one call, so that is one question for up to 200 parts.
After an update of Parametrus restart the AI program, because it reads the list of tools only at start.

**Parts made by a graph are locked**, because the next solution would overwrite the change: parts of nodes in the open graph, and parts
that carry a mark in the model, so they are recognised when their graph is not open. The mark is the owner tag of the bridge in FreeCAD and Blender, and the
user attribute `PRMTRS_GRAPH` in Tekla (value = the part's own GUID, so copies made in Tekla are free). In Tekla the parts of a
component made by a graph are locked as well. Tekla parts baked by an older version get the mark with the next solution. *Release objects* at the node
removes the mark. A copy made in FreeCAD or Blender keeps the tag and stays locked.

**Profile and material in FreeCAD and Blender** can be changed on beams, columns and plates made by Parametrus (bridge 0.8.18 or newer): they
keep the arguments they were made with and are built again from them. Parts that were moved or edited by hand, and parts of other
origin, are refused; name, attributes and deleting work for every part. In Blender the id of a part is its object name: a new name is a new id
(`renamed` in the answer).

**Undo:** every call is one undo step in the host program, not in the editor. If an operation fails, FreeCAD and Blender take the
whole call back; Tekla keeps what was done until then as one undo step, and the answer says so.

**Log:** every change is written to `%AppData%\Parametrus\agent-log\model-<date>.jsonl` with the operations and the state of the parts before.

Code: rules in `Parametrus.Core/Modeling/ModelActions.cs`, hosts in `Parametrus.Tekla/TeklaModelAccess.cs`, `Parametrus.Bridge/BridgeModelAccess.cs`,
`freecad/ParametrusBridge/parametrus_model.py` and `blender/parametrus_bridge/model.py`.
