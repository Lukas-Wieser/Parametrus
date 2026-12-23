# Importing and exporting .gh definitions

Not every function has a counterpart yet; the report lists what was replaced. Back to the [README](../README.md).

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
