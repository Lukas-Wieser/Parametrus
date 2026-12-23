# Working in the editor

Mouse and keyboard, data trees, live objects and custom nodes. All nodes: [NODES.md](NODES.md). Back to the [README](../README.md).

## Editor

| Light colour mode | Node suggestions (wire dropped on empty canvas) | Data type symbols at the ports |
|---|---|---|
| ![Editor in light colour mode](images/editor-light.png) | ![Node suggestions](images/wire-suggestions.png) | ![Port data type symbols](images/port-types.png) |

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
| Slider value | drag the slider; the button right of it switches between applying the value while dragging (lightning) and on mouse release (arrow), saved per slider |
| Slider number | double-click the number to type a value (outside min/max extends the range, more decimals are taken over); double-click next to it for value, min, max, decimals |
| Quick entry | in *Add node*: `15` = slider with value 15 (0 … 100), `0<15<50` or `0..50` set the range, `2.50` = 2 decimals; `-5`, `*2`, `>10` = operator with B set |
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
