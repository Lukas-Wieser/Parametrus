# Host programs: Tekla, FreeCAD, Blender, DetailCraft

How Parametrus connects to the host programs, how to set each one up, and what the hosts share. Back to the [README](../README.md).

There is one application, **Parametrus** (`src/Parametrus`). One or more hosts are active per session and only their node libraries are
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
(presets, Get/Set property, ...) use the first selected host. Thanks to the host groups (see [Same file, same result](#same-file-same-result-in-all-hosts)) every host opens files made with
the others.

Adding a host = new node library + adapter + an entry in `src/Parametrus/Program.cs`, without changes to editor or core.

FreeCAD and Blender also share `Parametrus.Bridge`: the node classes (Beam, Column, Plate, Box, …, Object Info, Python)
exist there once, generically; each host only declares `[Node("<host>.…")] class X : BridgeBeamNode<Obj, Binding> { }`.
Both Python bridges speak the same protocol (commands `beam`, `column`, `plate`, `solid`, `boolean`, `list`, `details`, …;
lengths always in mm). A new Python-capable host therefore only needs a bridge add-on and a binding class.

## DetailCraft setup (prototype)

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

## FreeCAD setup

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

## Blender setup

1. Start Parametrus with host Blender. Parametrus installs the bridge addon itself at every start (copies `blender/parametrus_bridge` to
   `%APPDATA%\Blender Foundation\Blender\<version>\scripts\addons`, on Linux `~/.config/blender/<version>/scripts/addons`;
   Blender must have been started once before) and enables it once in Blender's preferences.
2. Start Blender normally or with *Solution → Blender → Start Blender with bridge* (`blender --addons parametrus_bridge`).
   Panel in the 3D view: sidebar → *Parametrus* (start/stop). Port in the add-on preferences or `PARAMETRUS_BLENDER_PORT`.
3. Units: Parametrus works in mm, Blender in m (factor 0.001, `PARAMETRUS_BLENDER_SCALE`). Everything returned by the bridge is in mm.

Blender nodes (category *Blender*): the same as for FreeCAD; beams/columns/plates are meshes (profiles: I/H catalogue
HEA/HEB/HEM/IPE or parametric, additionally `I300x150x7x10`), Boolean with the exact solver, Get/Set Property also for
paths (`location`, `data.name`) and custom properties, material with colour (`#RRGGBB`).

## Steel sections (FreeCAD and Blender)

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

## Same file, same result in all hosts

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
