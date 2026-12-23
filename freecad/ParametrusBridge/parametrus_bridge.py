# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Parametrus bridge for FreeCAD
# A small JSON-over-TCP server that lets Parametrus create, change, query and delete objects
# in the running FreeCAD. One request per line: {"id":1,"cmd":"beam","args":{...}}
# answer per line: {"id":1,"ok":true,"result":...} or {"id":1,"ok":false,"error":"..."}.
#
# GUI: the socket runs in a thread, commands run on the Qt main thread (QTimer).
# Console (freecadcmd): serve_forever() handles commands directly in the main thread.
# Listens on 127.0.0.1 only. Port: env PARAMETRUS_FREECAD_PORT or 47800.

import json
import math
import os
import socket
import sys
import threading
import time
import traceback
import queue
import fnmatch

import FreeCAD as App

import parametrus_profiles as profiles
import parametrus_ifc
import parametrus_aet
import parametrus_model

VERSION = "0.8.18"
DEFAULT_PORT = 47800
_server = None


def default_port():
    try:
        return int(os.environ.get("PARAMETRUS_FREECAD_PORT", os.environ.get("NODUS_FREECAD_PORT", DEFAULT_PORT)))
    except ValueError:
        return DEFAULT_PORT


def _port_owner(port):
    """Linux: the process listening on the port, as 'name (PID n)'; None when unknown or not Linux."""
    try:
        inodes = set()
        for fn in ("/proc/net/tcp", "/proc/net/tcp6"):
            try:
                with open(fn) as f:
                    next(f)
                    for line in f:
                        p = line.split()
                        if int(p[1].rsplit(":", 1)[1], 16) == port and p[3] == "0A":
                            inodes.add(p[9])
            except (OSError, StopIteration, ValueError, IndexError):
                pass
        if not inodes:
            return None
        for pid in os.listdir("/proc"):
            if not pid.isdigit():
                continue
            try:
                for fd in os.listdir("/proc/%s/fd" % pid):
                    link = os.readlink("/proc/%s/fd/%s" % (pid, fd))
                    if link.startswith("socket:[") and link[8:-1] in inodes:
                        with open("/proc/%s/comm" % pid) as f:
                            name = f.read().strip()
                        return "%s (PID %s%s)" % (name, pid, ", this %s" % "FreeCAD" if pid == str(os.getpid()) else "")
            except OSError:
                continue
    except Exception:
        pass
    return None


def _bind(port):
    """Listening socket on 127.0.0.1:port; a clear message when the port is taken."""
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        s.bind(("127.0.0.1", port))
        s.listen(4)
        return s
    except OSError as e:
        s.close()
        if e.errno not in (98, 48, 10048):   # EADDRINUSE on Linux, macOS, Windows
            raise
        who = _port_owner(port)
        raise OSError(e.errno, "port %d is already in use%s. Is another FreeCAD with the Parametrus bridge running? "
                      "Close it, or use another port (env PARAMETRUS_FREECAD_PORT here and in Parametrus)." % (port, " by " + who if who else ""))


# ---------------------------------------------------------------- helpers

def V(p):
    return App.Vector(float(p[0]), float(p[1]), float(p[2]))


def L(v):
    return [v.x, v.y, v.z]


def doc(args=None, create=True):
    name = (args or {}).get("doc")
    if name:
        d = App.getDocument(name) if name in App.listDocuments() else None
        if d is None:
            raise ValueError("Document '%s' is not open" % name)
        return d
    d = App.ActiveDocument
    if d is None and create:
        d = App.newDocument("Parametrus")
    if d is None:
        raise ValueError("No active document")
    return d


def find(d, name):
    if not name:
        return None
    if "#" in name:
        dn, on = name.split("#", 1)
        if dn:
            if dn not in App.listDocuments():
                return None          # object of a document that is no longer open
            d = App.getDocument(dn)
        name = on
    o = d.getObject(name)
    if o is None:
        o = _replacement(d, name)       # shared member made a part of its own (unshare): the node still has the old name
    return o


_replaced = {}                # document name -> {name of an unshared link: name of the part that replaced it}


def _replacement(d, name):
    """Part that replaced the shared member `name` (unshare), else None. One scan per document, then a lookup."""
    m = _replaced.get(d.Name)
    if m is None:
        m = _replaced[d.Name] = {o.ParametrusReplaces: o.Name for o in d.Objects
                                 if REPLACES in o.PropertiesList and o.ParametrusReplaces}
    n = m.get(name)
    o = d.getObject(n) if n else None
    if o is None or getattr(o, REPLACES, "") != name:
        m.pop(name, None)
        return None
    return o


def recompute_touched(d):
    """Recomputes the document when objects are touched. Parametrus recomputes once at the end of a solution (not after every
    node), so commands that read shapes (details, properties, Python, bolt groups) bring the model up to date first."""
    if any("Touched" in o.State for o in d.Objects):
        d.recompute()


def _target(o):
    """The object itself, or for an App::Link (identical parts shared, see member) the linked master."""
    if o is not None and o.TypeId == "App::Link":
        t = o.getLinkedObject(True)
        return t if t is not None else o
    return o


def _shape(o):
    """Shape in global coordinates, also for links."""
    if o.TypeId == "App::Link":
        import Part
        return Part.getShape(o)
    return getattr(o, "Shape", None)


def info(o):
    r = {"doc": o.Document.Name, "name": o.Name, "label": o.Label, "type": o.TypeId}
    t = _target(o)
    if hasattr(t, "IfcType"):
        r["ifc"] = t.IfcType
        r["kind"] = t.IfcType
    return r


def _set(o, prop, value):
    """Assigns only when the value differs: every assignment marks the object touched and costs a recompute."""
    try:
        old = getattr(o, prop)
        if isinstance(value, App.Placement):
            if old.isSame(value, 1e-7):
                return
        elif isinstance(value, App.Vector):
            if (old - value).Length < 1e-9:
                return
        elif isinstance(value, float) or hasattr(old, "Value"):
            if abs(float(getattr(old, "Value", old)) - float(value)) < 1e-9:
                return
        elif old == value:
            return
    except Exception:
        pass
    setattr(o, prop, value)


def placement(origin, xaxis, yaxis):
    """Placement whose local X/Y axes are xaxis/yaxis (Z = X x Y)."""
    x = V(xaxis).normalize()
    y = V(yaxis)
    z = x.cross(y).normalize()
    y = z.cross(x).normalize()
    m = App.Matrix(x.x, y.x, z.x, 0, x.y, y.y, z.y, 0, x.z, y.z, z.z, 0, 0, 0, 0, 1)
    return App.Placement(V(origin), App.Rotation(m))


def plane_placement(pl):
    if not pl:
        return App.Placement()
    return placement(pl["o"], pl["x"], pl["y"])


# ---------------------------------------------------------------- profiles

_presets = None


def presets():
    global _presets
    if _presets is None:
        try:
            import ArchProfile
            _presets = {}
            for p in ArchProfile.readPresets():
                _presets[p[2].replace(" ", "").upper()] = p
        except Exception:
            _presets = {}
    return _presets


def _num(s):
    return float(s.replace(",", "."))


def parse_profile(text):
    """Section for a profile name: [0, "Parametrus", name, "PARAMETRUS", (outer, inner)] from the shared section table
    (parametrus_profiles.section, same loops as every other host), else the FreeCAD profile catalogue as fallback."""
    t = (text or "").strip()
    try:
        return [0, "Parametrus", profiles.section_name(t), "PARAMETRUS", profiles.member_section(t, corner_segments=6)]
    except ValueError:
        p = presets().get(t.replace(" ", "").upper())
        if p is not None:
            return list(p)
        raise


# ---------------------------------------------------------------- object building

_materials = {}


def _is_material(o):
    """Arch/BIM material (the type differs between FreeCAD versions: App::MaterialObjectPython, FeaturePython ...)."""
    if "Material" in o.TypeId:
        return True
    proxy = getattr(o, "Proxy", None)
    return proxy is not None and "Material" in type(proxy).__name__ and "Material" in o.PropertiesList


def material(d, name):
    """One material object per grade and document, reused by every part and every solution. Found by the hidden
    property NodusMaterial (the label alone is not reliable: FreeCAD renames a label that is already taken), else by label."""
    if not name:
        return None
    k = (d.Name, name)
    m = _materials.get(k)
    try:
        if m is not None and d.getObject(m.Name) is m:
            return m
    except Exception:
        pass                                    # deleted meanwhile
    found = None
    for o in d.Objects:
        if "NodusMaterial" in o.PropertiesList:
            if o.NodusMaterial == name:
                found = o
                break
        elif found is None and o.Label == name and _is_material(o):
            found = o
    m = found
    if m is None:
        import Arch
        m = Arch.makeMaterial(name)
        if m.Label != name:
            try:
                m.Label = name
            except Exception:
                pass
    if "NodusMaterial" not in m.PropertiesList:
        m.addProperty("App::PropertyString", "NodusMaterial", "Parametrus", "Material grade this object stands for")
        try:
            m.setEditorMode("NodusMaterial", 2)
        except Exception:
            pass
        m.NodusMaterial = name
    _materials[k] = m
    return m


def _remove(d, o):
    if o is None:
        return
    if CUT_TARGET in o.PropertiesList:         # cut plane: out of its part's Subtractions first
        t = d.getObject(o.getPropertyByName(CUT_TARGET) or "")
        if t is not None and o in (getattr(t, "Subtractions", None) or []):
            t.Subtractions = [x for x in t.Subtractions if x != o]
    if parametrus_aet.is_bolt_group(o):
        parametrus_aet.remove(d, o)
        return
    try:
        if hasattr(o, "Base") and o.Base is not None and o.Base.Name.startswith(("Profile", "PlateOutline", "PolyBeamShape")):
            base = o.Base
            o.Base = None
            d.removeObject(base.Name)
    except Exception:
        pass
    d.removeObject(o.Name)


def _apply_common(d, o, a):
    if a.get("label"):
        _set(o, "Label", a["label"])
    if a.get("material") and hasattr(o, "Material"):
        m = material(d, a["material"])
        if m is not None and o.Material != m:
            o.Material = m
    if a.get("ifcType") and hasattr(o, "IfcType"):
        try:
            _set(o, "IfcType", a["ifcType"])
        except Exception:
            pass
    if a.get("color") and App.GuiUp:
        try:
            c = a["color"]
            _set(o.ViewObject, "ShapeColor", (c[0] / 255.0, c[1] / 255.0, c[2] / 255.0))
        except Exception:
            pass
    for k, v in (a.get("props") or {}).items():
        if k not in o.PropertiesList:
            o.addProperty("App::PropertyString", k, "Parametrus", "Part attribute from Parametrus")
        _set(o, k, str(v))


IFC_SETS = ("Parametrus Common", "Parametrus Quantity") + tuple(parametrus_ifc.COMMON_PSETS.values())


def _ifc_attributes(o, ifc, profile, quantities, a):
    """IFC data for FreeCAD's IFC export (see parametrus_ifc): property sets in IfcProperties ("name;;pset" ->
    "type;;value"), ObjectType = part name, Description = profile, a stable GlobalId; other sets are kept.
    App::Links (shared members) can't hold these (their properties are the master's): they get the same data as
    JSON in their own property NodusIfc, and the Parametrus IFC export turns them into Arch clones (see export)."""
    sets = parametrus_ifc.psets(ifc, profile, a.get("material") or "", quantities, a.get("props"))
    entries = {}
    for pset, vals in sets.items():
        for name, (typ, val) in vals.items():
            if isinstance(val, bool):
                val = "True" if val else "False"
            elif isinstance(val, float):
                val = repr(round(val, 9))
            entries["%s;;%s" % (name, pset)] = "%s;;%s" % (typ, val)
    attrs = {"ObjectType": sets["Parametrus Common"]["Name"][1], "Description": profile or ""}
    name = a.get("label") or o.Label
    if o.TypeId == "App::Link":
        if "NodusIfc" not in o.PropertiesList:
            o.addProperty("App::PropertyString", "NodusIfc", "Parametrus", "IFC data of this shared part (Parametrus IFC export)")
            if App.GuiUp:
                o.setEditorMode("NodusIfc", 2)
        try:
            guid = json.loads(o.NodusIfc or "{}").get("guid")
        except ValueError:
            guid = None
        data = {"type": ifc, "name": name, "guid": guid or parametrus_ifc.new_guid(), "attrs": attrs, "props": entries}
        _set(o, "NodusIfc", json.dumps(data, sort_keys=True))
        return
    if "IfcProperties" not in o.PropertiesList:
        return
    old = dict(o.IfcProperties or {})
    new = {k: v for k, v in old.items() if k.split(";;")[-1] not in IFC_SETS}
    new.update(entries)
    if new != old:
        o.IfcProperties = new
    for prop, val in attrs.items():
        if prop in o.PropertiesList:
            _set(o, prop, val)
    if "GlobalId" in o.PropertiesList and not o.GlobalId:
        o.GlobalId = parametrus_ifc.new_guid()            # stable id; FreeCAD's exporter writes it as GlobalId
    if "NodusIfcName" not in o.PropertiesList:
        o.addProperty("App::PropertyString", "NodusIfcName", "Parametrus", "Name in the IFC export (the label may get a number)")
        if App.GuiUp:
            o.setEditorMode("NodusIfcName", 2)
    _set(o, "NodusIfcName", name)


def _table_area(name):
    """Cross-section area of a table profile with root radii (producer tables), else None (modelled polygon)."""
    try:
        sec = profiles.resolve(name)
        return profiles.area(sec) if sec is not None else None
    except Exception:
        return None


def _section(prof, base):
    """Section values (mm) of a Parametrus table profile, or of a FreeCAD catalogue profile shape."""
    if prof[3] == "PARAMETRUS":
        return parametrus_ifc.section_values(prof[4][0], prof[4][1], _table_area(prof[2]))
    shp = base.Shape
    bb = shp.BoundBox
    outer = max(shp.Wires, key=lambda w: w.BoundBox.DiagonalLength) if shp.Wires else None
    per_o = outer.Length if outer is not None else 0.0
    return dict(area=shp.Area, outer_perimeter=per_o, inner_perimeter=sum(w.Length for w in shp.Wires) - per_o,
                width=bb.XLength, height=bb.YLength)


# section geometry version of member profiles: "start" = mirrored as seen from the start point (Tekla), bridge 0.6.1;
# "start-c" = round sections as true circles, bridge 0.7.2; profile objects and shared masters of older bridges are rebuilt
SECTION_VIEW = "start-c"


def _profile_name(base):
    if base is None:
        return None
    if hasattr(base, "NodusProfile"):
        return base.NodusProfile
    prof = getattr(getattr(base, "Proxy", None), "Profile", None)
    return prof[2] if prof else None


def _make_profile_base(d, prof):
    """Profile object for Arch.makeStructure: FreeCAD Arch profile, or a Part face from the Parametrus section table."""
    import Arch
    if prof[3] != "PARAMETRUS":
        return Arch.makeProfile(prof)
    face = _section_face(prof, prof[4], (0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0), (0.0, 0.0, 1.0))
    o = d.addObject("Part::Feature", "Profile")
    o.Shape = face
    o.addProperty("App::PropertyString", "NodusProfile", "Parametrus", "Section name (Parametrus section table)")
    o.NodusProfile = prof[2]
    o.addProperty("App::PropertyString", "ParametrusSectionView", "Parametrus", "Section seen from the member start (Tekla)")
    o.ParametrusSectionView = SECTION_VIEW
    o.Label = prof[2]
    return o


def _position(a):
    return dict(rotation=a.get("rotation", "TOP"), rotation_offset=float(a.get("rotation_offset", 0.0)),
                plane=a.get("plane", "MIDDLE"), plane_offset=float(a.get("plane_offset", 0.0)),
                depth=a.get("depth", "MIDDLE"), depth_offset=float(a.get("depth_offset", 0.0)))


def _outer_loop(prof, base):
    """Outer loop (or bounding rectangle for catalogue profiles) for the placement rules."""
    if prof[3] == "PARAMETRUS":
        return prof[4][0]
    bb = base.Shape.BoundBox
    return [(bb.XMin, bb.YMin), (bb.XMax, bb.YMax)]


MASTERS = "Parametrus shared parts"


def _masters(d):
    g = d.getObject("NodusShared")
    if g is None:
        g = d.addObject("App::DocumentObjectGroup", "NodusShared")
        g.Label = MASTERS
        if App.GuiUp:
            try:
                g.ViewObject.Visibility = False
            except Exception:
                pass
    return g


def _share_key(prof, length, ifc, a):
    return json.dumps([prof[2], SECTION_VIEW, round(length, 4), ifc, a.get("material") or "", a.get("color") or "",
                       sorted((a.get("props") or {}).items())], sort_keys=True, default=str)


def _master(d, prof, length, ifc, a):
    """Hidden Arch structure for one combination of section, length and attributes; identical members link to it
    (App::Link: one shape for all, so creating and recomputing many equal beams costs almost nothing)."""
    key = _share_key(prof, length, ifc, a)
    g = _masters(d)
    for m in g.Group:
        if getattr(m, "NodusShareKey", None) == key:
            return m
    import Arch
    base = _make_profile_base(d, prof)
    if prof[3] != "PARAMETRUS":
        d.recompute()
    m = Arch.makeStructure(base, height=length)
    m.Normal = App.Vector(0, 0, 1)
    m.addProperty("App::PropertyString", "NodusShareKey", "Parametrus", "Shared part key")
    m.NodusShareKey = key
    m.IfcType = ifc
    a2 = dict(a)
    a2["label"] = "%s %s %.0f (shared)" % (ifc, prof[2], length)
    _apply_common(d, m, a2)
    g.addObject(m)
    if App.GuiUp:
        for x in (m, base):
            try:
                x.ViewObject.Visibility = False
            except Exception:
                pass
    return m


ARGS = "ParametrusArgs"
UNSHARED = "ParametrusUnshared"
REPLACES = "ParametrusReplaces"


def shared_link(o):
    """o is a shared member (App::Link on a hidden master) that can be made a part of its own."""
    return o is not None and o.TypeId == "App::Link" and ARGS in o.PropertiesList and getattr(o, ARGS, "")


def unshare(d, link):
    """Makes a shared member (App::Link) a part of its own, e.g. because bolt holes are cut into it: same member
    arguments, share off. The new part keeps the owner and folder of the link, remembers the link's name (the node
    still asks for it, see redirect) and stays unshared in later solutions."""
    a = json.loads(link.getPropertyByName(ARGS))
    ifc = a.pop("_ifc", "Beam")
    a["share"], a["name"] = False, None
    a["doc"] = d.Name
    owner = link.getPropertyByName(OWNER) if OWNER in link.PropertiesList else None
    group = link.getParentGroup()
    old = link.Name
    d.removeObject(old)
    o = d.getObject(member(a, ifc)["name"])
    for prop, doc_ in ((UNSHARED, "Part of its own: bolt holes (not shared with identical members)"),
                       (REPLACES, "Shared member this part replaces")):
        o.addProperty("App::PropertyString" if prop == REPLACES else "App::PropertyBool", prop, "Parametrus", doc_)
        o.setEditorMode(prop, 2)
    o.ParametrusUnshared = True
    o.ParametrusReplaces = old
    if d.Name in _replaced:
        _replaced[d.Name][old] = o.Name
    _tag(o, owner)
    if group is not None:
        group.addObject(o)
    return o


def _redirect(d, name, owner):
    """Part that replaced the shared member `name` of this node (unshare), else None."""
    if not name:
        return None
    if "#" in name:
        dn, name = name.split("#", 1)
        if dn and dn in App.listDocuments():
            d = App.getDocument(dn)
    o = _replacement(d, name)
    return o if o is not None and _owns(o, owner) else None


def cleanup_masters(d):
    """Removes shared masters no link uses any more."""
    g = d.getObject("NodusShared")
    if g is None:
        return
    for m in list(g.Group):
        if not any(x.TypeId == "App::Link" for x in m.InList):
            g.removeObject(m)
            _remove(d, m)


def member(a, default_ifc):
    """Beam/column: Arch Structure extruded from a profile, placed by parametrus_profiles.member_frame (same rules as Tekla).
    With "share" (default) identical members are App::Links to one hidden master structure."""
    import Arch
    d = doc(a)
    prof = parse_profile(a.get("profile", "HEA300"))
    ifc = a.get("ifcType") or default_ifc
    share = a.get("share", True)
    o = find(d, a.get("name"))
    if o is not None and UNSHARED in o.PropertiesList:
        share = False                     # got bolt holes: stays a part of its own (see unshare)
        if getattr(o, REPLACES, ""):
            o.ParametrusReplaces = ""          # the node knows the new name now
    is_link = o is not None and o.TypeId == "App::Link"
    if o is not None and (is_link != bool(share) or not (is_link or (hasattr(o, "Base") and hasattr(o, "Height") and o.TypeId == "Part::FeaturePython"))):
        _remove(d, o)
        o = None
    label = a.get("label") or "%s %s" % (ifc, prof[2])
    a = dict(a)
    a["label"] = label
    if share:
        tmp = None
        if prof[3] == "PARAMETRUS":
            outer = prof[4][0]
        else:
            # catalogue profile: bounding box of the profile shape for the placement rules
            tmp = _make_profile_base(d, prof)
            d.recompute()
            outer = _outer_loop(prof, tmp)
        sec = _section(prof, tmp)
        if tmp is not None:
            d.removeObject(tmp.Name)
        origin, u, v, w, length = profiles.member_frame(tuple(a["start"]), tuple(a["end"]), outer, **_position(a))
        m = _master(d, prof, length, ifc, a)
        if o is None:
            o = d.addObject("App::Link", "Member")
        if o.LinkedObject != m:
            o.LinkedObject = m
        _set(o, "Placement", placement(list(origin), list(u), list(v)))
        _set(o, "Label", label)
        _ifc_attributes(o, ifc, prof[2], parametrus_ifc.member_quantities(sec, length, a.get("material")), a)
        parametrus_model.keep_args(o, a, default_ifc)      # to make it a part of its own (unshare) or change its section
        return info(o)
    if o is not None:
        base = o.Base
        same = _profile_name(base) == prof[2] and ((prof[3] == "PARAMETRUS" and getattr(base, "ParametrusSectionView", "") == SECTION_VIEW) or list(getattr(getattr(base, "Proxy", None), "Profile", None) or [])[2:] == prof[2:])
        if not same:
            if base is not None:
                o.Base = None
                d.removeObject(base.Name)
            base = _make_profile_base(d, prof)
            o.Base = base
    else:
        base = _make_profile_base(d, prof)
        o = Arch.makeStructure(base, height=1.0)
    _set(base, "Placement", App.Placement())
    if prof[3] != "PARAMETRUS":
        d.recompute()
    origin, u, v, w, length = profiles.member_frame(tuple(a["start"]), tuple(a["end"]), _outer_loop(prof, base), **_position(a))
    _set(o, "Height", length)
    if App.GuiUp:
        try:
            base.ViewObject.Visibility = False
        except Exception:
            pass
    _set(o, "Normal", App.Vector(0, 0, 1))
    _set(o, "Placement", placement(list(origin), list(u), list(v)))
    _set(o, "IfcType", ifc)
    _apply_common(d, o, a)
    _ifc_attributes(o, ifc, prof[2], parametrus_ifc.member_quantities(_section(prof, base), length, a.get("material")), a)
    parametrus_model.keep_args(o, a, default_ifc)
    return info(o)


def _section_face(prof, loops, o, u, v, w):
    """Planar section face in 3D (section x -> u, y -> v at o, normal w): true circles for round sections (smooth
    surfaces with few edges, like native FreeCAD tubes), else the polygon loops."""
    import Part
    rnd = profiles.round_section(prof[2])
    def wire(loop, dia):
        if rnd is not None:
            return Part.Wire(Part.makeCircle(dia / 2.0, App.Vector(*o), App.Vector(*w)))
        pts = [App.Vector(*profiles._add(o, profiles._add(profiles._mul(u, x), profiles._mul(v, y)))) for x, y in loop]
        clean = [p for i, p in enumerate(pts) if (p - pts[i - 1]).Length > 1e-9]
        return Part.makePolygon(clean + [clean[0]])
    outer, inner = loops
    face = Part.Face(wire(outer, rnd[0] if rnd else None))
    if inner:
        face = face.cut(Part.Face(wire(inner, rnd[1] if rnd else None))).Faces[0]
    return face


def _halfspace(point, normal, size):
    """Large box on the +normal side of the plane through point."""
    import Part
    box = Part.makeBox(2 * size, 2 * size, size, App.Vector(-size, -size, 0))
    box.Placement = App.Placement(App.Vector(*point), App.Rotation(App.Vector(0, 0, 1), App.Vector(*normal))).multiply(box.Placement)
    return box


def _guard_arch_areas():
    """FreeCAD BIM bug workaround (26.3): ArchComponent.AreaCalculator fuses the projected horizontal faces and catches
    only Part.OCCError, but OCC raises ValueError "Null shape" for tangent circular outlines (round poly beams whose
    bend sits on a vertical tube end). The recompute of the whole component then fails. Here any error of that step
    resets the areas with a warning, as FreeCAD does for OCC errors."""
    import importlib
    for name in ("ArchComponent", "BIM.ArchComponent"):     # both names can be loaded as separate modules
        try:
            _guard_calculator(getattr(importlib.import_module(name), "AreaCalculator", None))
        except ImportError:
            pass


def _parametrus_part(o):
    """Arch object made by Parametrus (owner tag, shared master, profile or IFC data of the bridge)."""
    try:
        return any(p.startswith("Parametrus") for p in o.PropertiesList)
    except Exception:
        return False


def arch_areas_wanted():
    """FreeCAD preference Mod/ParametrusBridge/ArchAreas (default off): FreeCAD's own area properties for Parametrus parts."""
    try:
        return App.ParamGet("User parameter:BaseApp/Preferences/Mod/ParametrusBridge").GetBool("ArchAreas", False)
    except Exception:
        return False


def _guard_calculator(calc):
    comp = getattr(calc, "compute", None)
    if comp is not None and not getattr(comp, "_parametrus_skip", False):
        def compute(self):
            # VerticalArea / HorizontalArea / PerimeterLength cost ~40 ms per part and recompute (fuse + project of the
            # faces): most of the time of a big solution with bolt groups. Parametrus gives its parts their own IFC base
            # quantities (parametrus_ifc), so FreeCAD's areas stay as they are unless the preference ArchAreas is set.
            if _parametrus_part(self.obj) and not arch_areas_wanted():
                return None
            return comp(self)
        compute._parametrus_skip = True
        calc.compute = compute
    orig = getattr(calc, "_computeHorizontalAreaAndPerimeter", None)
    if orig is None or getattr(orig, "_parametrus_guard", False):
        return

    def guarded(self, faces):
        try:
            return orig(self, faces)
        except Exception as e:
            App.Console.PrintLog("Areas of %s not computed (FreeCAD: %s), set to 0\n" % (self.obj.Label, e))
            self.resetAreas()
    guarded._parametrus_guard = True
    calc._computeHorizontalAreaAndPerimeter = guarded


try:
    _guard_arch_areas()
except Exception:
    pass


def polybeam_shape(prof, points, radius, pos):
    """Poly beam solid from exact pieces (parametrus_profiles.polybeam_pieces): straight prisms cut at the mitres and
    revolved bends (torus segments), fused. Few smooth faces instead of a loft through many facetted rings."""
    outer, inner = prof[4]
    pieces = profiles.polybeam_pieces(points, outer, radius, **pos)
    ext = profiles.extents(outer)
    big = 4.0 * (ext[0] + ext[1]) + 1.0
    solids = []
    for pc in pieces:
        if pc[0] == "straight":
            _, o, u, v, w, length, m0, m1 = pc
            e0 = big if m0 else 0.0
            e1 = big if m1 else 0.0
            face = _section_face(prof, (outer, inner), profiles._sub(o, profiles._mul(w, e0)), u, v, w)
            solid = face.extrude(App.Vector(*profiles._mul(w, length + e0 + e1)))
            size = 4.0 * (length + 2 * big)
            if m0:
                solid = solid.cut(_halfspace(m0[0], profiles._mul(m0[1], -1), size))
            if m1:
                solid = solid.cut(_halfspace(m1[0], m1[1], size))
        else:
            _, o, u, v, c, axis, ang = pc
            w = profiles._cross(u, v)
            face = _section_face(prof, (outer, inner), o, u, v, w)
            solid = face.revolve(App.Vector(*c), App.Vector(*axis), ang)
        solids.append(solid)
    if len(solids) == 1:
        return solids[0]
    shape = solids[0].multiFuse(solids[1:]).removeSplitter()
    if shape.Solids and len(shape.Solids) == 1:
        return shape.Solids[0]
    return shape


def polybeam(a):
    """Poly beam: exact solid of straight pieces and bends (polybeam_shape, placement by parametrus_profiles)."""
    d = doc(a)
    prof = parse_profile(a.get("profile", "HEA300"))
    if prof[3] != "PARAMETRUS":
        raise ValueError("Poly Beam needs a profile of the Parametrus section table or a parametric profile")
    outer, inner = prof[4]
    _guard_arch_areas()
    shape = polybeam_shape(prof, [tuple(p) for p in a["points"]], float(a.get("radius", 0.0)), _position(a))
    import Arch
    o = find(d, a.get("name"))
    # Arch component on a hidden shape (a bare Part::Feature had no IFC type or property sets in the IFC export)
    if o is not None and not (o.TypeId == "Part::FeaturePython" and getattr(o, "Base", None) is not None
                              and o.Base.Name.startswith("PolyBeamShape")):
        _remove(d, o)
        o = None
    if o is None:
        base = d.addObject("Part::Feature", "PolyBeamShape")
        base.Shape = shape
        o = Arch.makeComponent(base, name="PolyBeam")
    else:
        o.Base.Shape = shape
    if App.GuiUp:
        try:
            o.Base.ViewObject.Visibility = False
        except Exception:
            pass
    if "NodusProfile" not in o.PropertiesList:
        o.addProperty("App::PropertyString", "NodusProfile", "Parametrus", "Section name (Parametrus section table)")
    o.NodusProfile = prof[2]
    ifc = a.get("ifcType") or "Beam"
    _set(o, "IfcType", ifc)
    a = dict(a)
    if not a.get("label"):
        a["label"] = "PolyBeam %s" % prof[2]
    _apply_common(d, o, a)
    pts = [tuple(p) for p in a["points"]]
    length = sum(math.sqrt(sum((q[k] - p[k]) ** 2 for k in range(3))) for p, q in zip(pts, pts[1:]))
    q = parametrus_ifc.member_quantities(parametrus_ifc.section_values(outer, inner, _table_area(prof[2])), length,
                                    a.get("material"), surface=shape.Area)
    _ifc_attributes(o, ifc, prof[2], q, a)
    return info(o)


def plate(a):
    """Contour plate: outline with chamfers, thickness from the profile (PL20), placed by parametrus_profiles.plate_solid."""
    import Arch
    import Part
    d = doc(a)
    t = profiles.plate_thickness(a.get("profile", "PL20"))
    base_pts, vec = profiles.plate_solid([tuple(p) for p in a["points"]], a.get("chamfers"), t, a.get("depth", "MIDDLE"), float(a.get("depth_offset", 0.0)))
    pts = [App.Vector(*p) for p in base_pts]
    face = Part.Face(Part.makePolygon(pts + [pts[0]]))
    o = find(d, a.get("name"))
    if o is not None and not (hasattr(o, "Base") and hasattr(o, "Height")):
        _remove(d, o)
        o = None
    if o is None:
        base = d.addObject("Part::Feature", "PlateOutline")
        base.Shape = face
        o = Arch.makeStructure(base, height=t)
    else:
        base = o.Base
        if base is None or base.TypeId != "Part::Feature":
            base = d.addObject("Part::Feature", "PlateOutline")
            o.Base = base
        base.Shape = face
        o.Height = t
    if App.GuiUp:
        try:
            base.ViewObject.Visibility = False
        except Exception:
            pass
    o.Normal = App.Vector(*vec).normalize()
    ifc = a.get("ifcType") or "Plate"
    _set(o, "IfcType", ifc)
    a = dict(a)
    if not a.get("label"):
        a["label"] = "Plate %s" % a.get("profile", "PL20")
    _apply_common(d, o, a)
    _ifc_attributes(o, ifc, a.get("profile", "PL20"),
                    parametrus_ifc.plate_quantities(base_pts, t, a.get("material")), a)
    parametrus_model.keep_args(o, a, "Plate")
    return info(o)


def solid(a):
    """Part primitives: box, cylinder, sphere, extrusion of a closed polyline."""
    import Part
    d = doc(a)
    kind = a["kind"]
    pl = plane_placement(a.get("plane"))
    if kind == "box":
        shape = Part.makeBox(float(a["x"]), float(a["y"]), float(a["z"]))
    elif kind == "cylinder":
        shape = Part.makeCylinder(float(a["radius"]), float(a["height"]))
    elif kind == "sphere":
        shape = Part.makeSphere(float(a["radius"]))
    elif kind == "extrude":
        pts = [V(p) for p in a["points"]]
        if (pts[0] - pts[-1]).Length > 1e-9:
            pts.append(pts[0])
        shape = Part.Face(Part.makePolygon(pts)).extrude(V(a["direction"]))
        pl = App.Placement()
    elif kind == "polyline":
        pts = [V(p) for p in a["points"]]
        shape = Part.makePolygon(pts)
        pl = App.Placement()
    else:
        raise ValueError("Unknown solid kind '%s'" % kind)
    o = find(d, a.get("name"))
    if o is not None and o.TypeId != "Part::Feature":
        _remove(d, o)
        o = None
    if o is None:
        o = d.addObject("Part::Feature", kind.capitalize())
    o.Shape = shape
    o.Placement = pl
    _apply_common(d, o, a)
    return info(o)


def boolean(a):
    d = doc(a)
    op = a.get("op", "cut").lower()
    types = {"cut": "Part::Cut", "fuse": "Part::Fuse", "union": "Part::Fuse", "common": "Part::Common", "intersect": "Part::Common"}
    if op not in types:
        raise ValueError("Unknown boolean '%s' (cut, fuse, common)" % op)
    base, tool = find(d, a["a"]), find(d, a["b"])
    if base is None or tool is None:
        raise ValueError("Boolean: object not found")
    o = find(d, a.get("name"))
    if o is not None and o.TypeId != types[op]:
        _remove(d, o)
        o = None
    if o is None:
        o = d.addObject(types[op], op.capitalize())
    o.Base = base
    o.Tool = tool
    if App.GuiUp:
        try:
            base.ViewObject.Visibility = False
            tool.ViewObject.Visibility = False
        except Exception:
            pass
    _apply_common(d, o, a)
    return info(o)


CUT_TARGET = "ParametrusCutTarget"


def cutplane(a):
    """Cut Plane (Tekla's CutPlane): removes the side of the part the plane normal points to. A hidden half-space solid in
    the Subtractions of the BIM part; a shared member (App::Link) becomes a part of its own first (see unshare)."""
    d = doc(a)
    target = find(d, a.get("target"))
    if target is None:
        raise ValueError("Cut Plane: part '%s' not found" % a.get("target"))
    if shared_link(target):
        target = unshare(d, target)
    if not (hasattr(target, "Subtractions") and target.TypeId == "Part::FeaturePython"):
        raise ValueError("Cut Plane: %s is not a BIM part (no Subtractions)" % target.Label)
    o = find(d, a.get("name"))
    if o is not None and CUT_TARGET not in o.PropertiesList:
        o = None
    if o is None:
        o = d.addObject("Part::Feature", "CutPlane")
        o.addProperty("App::PropertyString", CUT_TARGET, "Parametrus", "Part this plane cuts")
        o.addProperty("App::PropertyString", "NodusKey", "Parametrus", "Cut geometry key")
        for prop in (CUT_TARGET, "NodusKey"):
            o.setEditorMode(prop, 2)
    old = d.getObject(o.getPropertyByName(CUT_TARGET) or "")
    if old is not None and old is not target and o in (getattr(old, "Subtractions", None) or []):
        old.Subtractions = [x for x in old.Subtractions if x != o]
    _set(o, CUT_TARGET, target.Name)
    if recompute_needed(target):
        target.recompute(True)
    bb = target.Shape.BoundBox
    size = max(bb.DiagonalLength, 1.0) * 2 + 100.0
    point, normal = list(a["point"]), list(a["normal"])
    key = json.dumps([[round(v, 4) for v in point], [round(v, 6) for v in normal], round(size, -2)])
    if o.NodusKey != key:
        o.Shape = _halfspace(point, normal, size)
        o.NodusKey = key
    o.Label = a.get("label") or "Cut " + target.Label
    if App.GuiUp:
        try:
            o.ViewObject.Visibility = False
        except Exception:
            pass
    if o not in (target.Subtractions or []):
        target.Subtractions = list(target.Subtractions or []) + [o]
    return info(o)


def recompute_needed(o):
    return "Touched" in o.State or "Invalid" in o.State or o.Shape.isNull()


# ---------------------------------------------------------------- query

def to_json(v, depth=0):
    if v is None or isinstance(v, (bool, int, float, str)):
        return v
    if isinstance(v, App.Vector):
        return {"$v": L(v)}
    if isinstance(v, App.Placement):
        r = v.Rotation
        return {"$pl": {"o": L(v.Base), "x": L(r.multVec(App.Vector(1, 0, 0))), "y": L(r.multVec(App.Vector(0, 1, 0)))}}
    if hasattr(v, "Value") and hasattr(v, "Unit"):      # Quantity
        return v.Value
    if hasattr(v, "TypeId") and hasattr(v, "Name") and hasattr(v, "Document"):
        return {"$obj": info(v)}
    if isinstance(v, (list, tuple)) and depth < 3:
        return [to_json(x, depth + 1) for x in v]
    if isinstance(v, dict) and depth < 3:
        return {str(k): to_json(x, depth + 1) for k, x in v.items()}
    return str(v)


def from_json(v, d):
    if isinstance(v, dict):
        if "$v" in v:
            return V(v["$v"])
        if "$pl" in v:
            return plane_placement(v["$pl"])
        if "$obj" in v:
            return find(d, v["$obj"]["name"])
    if isinstance(v, list):
        return [from_json(x, d) for x in v]
    return v


def list_objects(a):
    d = doc(a, create=False) if App.ActiveDocument or a.get("doc") else None
    if d is None:
        return []
    t = (a.get("type") or "").strip()
    lab = (a.get("label") or "").strip()
    res = []
    for o in d.Objects:
        if o.Name == "NodusShared" or "NodusShareKey" in o.PropertiesList or "NodusGroupOwner" in o.PropertiesList or (o.Name.startswith("Profile") and any("NodusShareKey" in x.PropertiesList for x in o.InList)):
            continue                                  # hidden masters of shared members
        if t:
            ifc = getattr(_target(o), "IfcType", "") or ""
            if not (fnmatch.fnmatch(o.TypeId.lower(), t.lower()) or ifc.lower() == t.lower() or fnmatch.fnmatch(ifc.lower(), t.lower())):
                continue
        if lab and not fnmatch.fnmatch(o.Label.lower(), lab.lower()):
            continue
        if a.get("visibleOnly") and App.GuiUp and not o.ViewObject.Visibility:
            continue
        res.append(info(o))
    return res


def object_details(a):
    d = doc(a)
    recompute_touched(d)
    res = []
    for n in a["names"]:
        o = find(d, n)
        if o is None:
            res.append(None)
            continue
        r = info(o)
        r["placement"] = to_json(o.Placement)["$pl"] if hasattr(o, "Placement") else None
        shp = _shape(o)
        t = _target(o)
        if shp is not None and not shp.isNull():
            bb = shp.BoundBox
            r["bbox"] = [bb.XMin, bb.YMin, bb.ZMin, bb.XMax, bb.YMax, bb.ZMax]
            r["volume"] = shp.Volume
            r["area"] = shp.Area
            r["length"] = shp.Length
            r["valid"] = shp.isValid()
        if hasattr(t, "Height"):
            r["height"] = to_json(t.Height)
        mo = o if getattr(o, "Material", None) is not None else t
        if hasattr(mo, "Material") and mo.Material is not None:
            r["material"] = getattr(mo.Material, "NodusMaterial", None) or mo.Material.Label
        if hasattr(t, "Base") and _profile_name(t.Base):
            r["profile"] = _profile_name(t.Base)
        elif "NodusProfile" in t.PropertiesList:
            r["profile"] = t.NodusProfile
        if t is not o:
            r["shared"] = t.Name
        res.append(r)
    return res


def get_props(a):
    d = doc(a)
    recompute_touched(d)
    o = find(d, a["name"])
    if o is None:
        raise ValueError("Object '%s' not found" % a["name"])
    t = _target(o)
    names = a.get("props") or [n for n in o.PropertiesList if n not in (OWNER, ARGS)] + [n for n in t.PropertiesList if n not in o.PropertiesList and n not in ("NodusShareKey", OWNER, ARGS)]
    def val(n):
        if n in o.PropertiesList:
            return to_json(getattr(o, n))
        if t is not o and n in t.PropertiesList:      # shared member: attribute of the master
            return to_json(getattr(t, n))
        return None
    return {n: val(n) for n in names}


def set_prop(a):
    d = doc(a)
    o = find(d, a["name"])
    if o is None:
        raise ValueError("Object '%s' not found" % a["name"])
    p = a["prop"]
    t = _target(o)
    value = from_json(a.get("value"), d)
    if p not in o.PropertiesList and t is not o and p in t.PropertiesList:
        # shared member (link): give the link its own value (same type as the master's) instead of changing every member
        o.addProperty(t.getTypeIdOfProperty(p), p, "Parametrus", "Own value of this member")
    if p not in o.PropertiesList:
        if a.get("create"):
            if not p.isidentifier():
                raise ValueError("'%s' is not a valid property name (letters, digits and '_', no leading digit)" % p)
            o.addProperty(_prop_type(a.get("type"), value), p, "Parametrus", "Added by Parametrus")
        else:
            raise ValueError("Object '%s' has no property '%s'" % (o.Label, p))
    try:
        setattr(o, p, value)
    except (TypeError, ValueError):
        if o.getTypeIdOfProperty(p) not in ("App::PropertyString", "App::PropertyStringList"):
            raise
        setattr(o, p, [str(x) for x in value] if isinstance(value, list) else str(value))   # text property: store as text
    return info(o)


_PROP_TYPES = {
    "Bool": "App::PropertyBool", "Integer": "App::PropertyInteger", "Float": "App::PropertyFloat",
    "String": "App::PropertyString", "Vector": "App::PropertyVector", "Placement": "App::PropertyPlacement",
    "Link": "App::PropertyLink", "LinkList": "App::PropertyLinkList", "StringList": "App::PropertyStringList",
}


def _prop_type(hint, value):
    """FreeCAD property type for a new property: from the client's hint, else from the value."""
    if hint in _PROP_TYPES:
        return _PROP_TYPES[hint]
    if isinstance(value, bool):
        return "App::PropertyBool"
    if isinstance(value, int):
        return "App::PropertyInteger"
    if isinstance(value, float):
        return "App::PropertyFloat"
    if isinstance(value, App.Vector):
        return "App::PropertyVector"
    if isinstance(value, App.Placement):
        return "App::PropertyPlacement"
    if isinstance(value, App.DocumentObject):
        return "App::PropertyLink"
    if isinstance(value, list):
        if value and all(isinstance(x, App.DocumentObject) for x in value):
            return "App::PropertyLinkList"
        return "App::PropertyStringList"
    return "App::PropertyString"


OWNER = "ParametrusOwner"
FREE = "free:"          # tag of a part no graph manages: "free:<node>" = released by that node, "free:" = made by an agent


def _owns(o, owner):
    """True when o belongs to the node `owner`. Object names are reused by FreeCAD (and a saved graph keeps the names of
    another session's document), so a remembered name alone may point to an object of another node or to a shared master."""
    if not owner:
        return True
    if OWNER in o.PropertiesList:
        return o.getPropertyByName(OWNER) in (owner, FREE + owner)
    # object of an older bridge without owner tag: only a top-level part, never a master, profile or boolean input
    return "NodusShareKey" not in o.PropertiesList and all(
        x.TypeId == "App::DocumentObjectGroup" and x.Name != "NodusShared" for x in o.InList)


def _tag(o, owner):
    if not owner:
        return
    if OWNER not in o.PropertiesList:
        o.addProperty("App::PropertyString", OWNER, "Parametrus", "Node that created this object")
        try:
            o.setEditorMode(OWNER, 2)       # hidden in the property view
        except Exception:
            pass
    if o.getPropertyByName(OWNER) != owner:
        setattr(o, OWNER, owner)


ROOT_GROUP = "Parametrus"
_groups = {}


def _node_group(d, owner, title):
    """Folder of one Parametrus node in the model tree (inside the folder "Parametrus"), found again by the node id."""
    g = _groups.get((d.Name, owner))
    try:
        if g is not None and d.getObject(g.Name) is g:
            if title and g.Label != title:
                g.Label = title
            return g
    except Exception:
        pass                                    # deleted meanwhile
    for o in d.Objects:
        if "NodusGroupOwner" in o.PropertiesList and o.NodusGroupOwner == owner:
            if title and o.Label != title:
                o.Label = title
            _groups[(d.Name, owner)] = o
            return o
    root = None
    for o in d.Objects:
        if "NodusGroupOwner" in o.PropertiesList and o.NodusGroupOwner == "":
            root = o
            break
    if root is None:
        root = d.addObject("App::DocumentObjectGroup", "ParametrusParts")
        root.Label = ROOT_GROUP
        root.addProperty("App::PropertyString", "NodusGroupOwner", "Parametrus", "Folder of the parts made by Parametrus")
        root.setEditorMode("NodusGroupOwner", 2)
    g = d.addObject("App::DocumentObjectGroup", "ParametrusGroup")
    g.Label = title or "Parametrus node"
    g.addProperty("App::PropertyString", "NodusGroupOwner", "Parametrus", "Node whose parts this folder holds")
    g.setEditorMode("NodusGroupOwner", 2)
    g.NodusGroupOwner = owner
    root.addObject(g)
    _groups[(d.Name, owner)] = g
    return g


def _put_in_group(o, owner, title):
    """New parts go into the folder of their node; a part the user moved into another folder stays there."""
    try:
        if o.getParentGroup() is not None:
            return
        _node_group(o.Document, owner, title).addObject(o)
    except Exception:
        pass                                    # grouping is only for the model tree


def cleanup_groups(d):
    """Removes node folders that became empty (node deleted), and the Parametrus folder when it is empty."""
    for o in list(d.Objects):
        if "NodusGroupOwner" in o.PropertiesList and o.NodusGroupOwner and not o.Group:
            d.removeObject(o.Name)
    for o in list(d.Objects):
        if "NodusGroupOwner" in o.PropertiesList and not o.NodusGroupOwner and not o.Group:
            d.removeObject(o.Name)


def _owned(fn, redirect=False):
    """Bake command with "owner": the remembered object ("name") is only reused when it belongs to that node."""
    def run(a):
        owner = a.get("owner")
        r = None
        if redirect and a.get("name"):
            o = find(doc(a), a["name"])
            if o is None or not _owns(o, owner):     # only after unshare(): no scan of the whole document per member
                r = _redirect(doc(a), a["name"], owner)
        if r is not None:
            a = dict(a)
            a["name"] = r.Name
        if owner and a.get("name"):
            o = find(doc(a), a["name"])
            if o is not None and not _owns(o, owner):
                a = dict(a)
                a["name"] = None
        r = fn(a)
        if owner and isinstance(r, dict) and r.get("name"):
            o = App.getDocument(r["doc"]).getObject(r["name"])
            if o is not None:
                _tag(o, owner)
                _put_in_group(o, owner, a.get("group"))
        return r
    return run


def delete(a):
    d = doc(a, create=False)
    owner = a.get("owner")
    n = 0
    for name in a.get("names", []):
        o = find(d, name)
        if o is not None and _owns(o, owner):
            _remove(d, o)
            n += 1
    return n


def run_python(a):
    d = doc(a)
    recompute_touched(d)
    ns = {"App": App, "FreeCAD": App, "doc": d, "result": None}
    try:
        import Part
        ns["Part"] = Part
    except Exception:
        pass
    for k, v in (a.get("vars") or {}).items():
        ns[k] = from_json(v, d)
    exec(a["code"], ns)
    return to_json(ns.get("result"))


def selection(a):
    if not App.GuiUp:
        return []
    import FreeCADGui
    return [info(o) for o in FreeCADGui.Selection.getSelection()]


def doc_info(a):
    d = App.ActiveDocument
    if d is None:
        return None
    return {"name": d.Name, "label": d.Label, "file": d.FileName, "objects": len(d.Objects)}


def recompute(a):
    d = doc(a, create=False) if App.ActiveDocument or a.get("doc") else None
    if d is None:
        return 0
    cleanup_masters(d)
    cleanup_groups(d)
    try:
        # the end of the solution (AET's batch: rebuild and recompute of the bolt groups, holes, document recompute)
        # can come after more than FREEZE_IDLE s without write commands: keep the window frozen until it is done,
        # else FreeCAD's own progress bar flickers in the status bar
        freeze_gui()
        progress_text("Parametrus: FreeCAD recompute")
        parametrus_aet.flush(d)
        n = d.recompute()
    finally:
        thaw_gui()
        hide_progress()
    if App.GuiUp and a.get("fit"):
        try:
            import FreeCADGui
            FreeCADGui.SendMsgToActiveView("ViewFit")
        except Exception:
            pass
    return n


def new_doc(a):
    name = a.get("name") or "Parametrus"
    d = App.newDocument(name)
    App.setActiveDocument(d.Name)
    return doc_info(a)


def save_doc(a):
    d = doc(a, create=False)
    if a.get("file"):
        d.saveAs(a["file"])
    else:
        d.save()
    return doc_info(a)


# ---------------------------------------------------------------- IFC export

def _exportable(objs):
    """Objects to hand to FreeCAD's IFC exporter: groups expanded, without the hidden shared masters, their profiles
    and the hidden base shapes (the exporter takes those through their components)."""
    res, seen = [], set()

    def add(o):
        if o is None or o.Name in seen:
            return
        seen.add(o.Name)
        if o.Name == "NodusShared" or "NodusShareKey" in o.PropertiesList or _is_material(o):
            return                                            # helpers; materials are written with their parts
        if o.isDerivedFrom("App::DocumentObjectGroup"):
            for c in o.Group:
                add(c)
            return
        if any(getattr(x, "Base", None) == o or getattr(x, "CloneOf", None) == o for x in o.InList):
            return                                            # base shape / profile of a component
        if o.TypeId == "App::Link" and "NodusIfc" not in o.PropertiesList:
            App.Console.PrintWarning("Parametrus IFC export: '%s' is an App::Link without IFC data (older Parametrus version) "
                                     "and has no geometry in IFC. Run the Parametrus definition again.\n" % o.Label)
        res.append(o)

    for o in objs:
        add(o)
    return res


def _complete_ifc(path, d):
    """Post-processing with IfcOpenShell: IFC names without FreeCAD's label numbers, Qto_*BaseQuantities from
    "Parametrus Quantity", mass units."""
    import ifcopenshell
    import ifcopenshell.util.element as ue
    f = ifcopenshell.open(path)
    by_guid = {}
    for o in d.Objects:
        if "NodusIfcName" in o.PropertiesList and getattr(o, "GlobalId", ""):
            by_guid[o.GlobalId] = o
    proj = f.by_type("IfcProject")
    ua = proj[0].UnitsInContext if proj else None
    if ua is not None:
        have = {getattr(u, "UnitType", None) for u in ua.Units}
        units = list(ua.Units)
        if "MASSUNIT" not in have:
            units.append(f.create_entity("IfcSIUnit", UnitType="MASSUNIT", Prefix="KILO", Name="GRAM"))
        if "MASSDENSITYUNIT" not in have:
            kg = [u for u in units if getattr(u, "UnitType", None) == "MASSUNIT"][0]
            m = [u for u in units if getattr(u, "UnitType", None) == "LENGTHUNIT"]
            if m:
                dims = [f.create_entity("IfcDerivedUnitElement", Unit=kg, Exponent=1),
                        f.create_entity("IfcDerivedUnitElement", Unit=m[0], Exponent=-3)]
                units.append(f.create_entity("IfcDerivedUnit", Elements=dims, UnitType="MASSDENSITYUNIT"))
        ua.Units = units
    history = (f.by_type("IfcOwnerHistory") or [None])[0]
    value_attr = {"IfcQuantityLength": "LengthValue", "IfcQuantityArea": "AreaValue",
                  "IfcQuantityVolume": "VolumeValue", "IfcQuantityWeight": "WeightValue"}
    count = 0
    for e in f.by_type("IfcElement"):
        o = by_guid.get(e.GlobalId)
        if o is not None and o.NodusIfcName:
            e.Name = o.NodusIfcName
        ps = ue.get_psets(e)
        q = ps.get("Parametrus Quantity")
        kind = e.is_a()[3:]
        if not q or kind not in parametrus_ifc.QUANTITY_SETS:
            continue
        qto, spec = parametrus_ifc.QUANTITY_SETS[kind]
        if qto in ps:
            continue
        quantities = [f.create_entity(ent, Name=name, **{value_attr[ent]: float(q[src])})
                      for src, name, ent in spec if src in q]
        if not quantities:
            continue
        eq = f.create_entity("IfcElementQuantity", GlobalId=ifcopenshell.guid.new(), OwnerHistory=history, Name=qto,
                             MethodOfMeasurement="BaseQuantities", Quantities=quantities)
        f.create_entity("IfcRelDefinesByProperties", GlobalId=ifcopenshell.guid.new(), OwnerHistory=history,
                        RelatedObjects=[e], RelatingPropertyDefinition=eq)
        count += 1
    f.write(path)
    return count


def _clone_for_ifc(d, link):
    """Temporary Arch clone of a shared member (App::Link) with its own IFC data: FreeCAD's IFC exporter writes no
    geometry or material for App::Links, but writes clones as mapped items of the master's shape."""
    import ArchComponent
    data = json.loads(link.NodusIfc)
    m = link.getLinkedObject(True)
    c = d.addObject("Part::FeaturePython", "NodusIfcClone")
    ArchComponent.Component(c)
    c.CloneOf = m
    c.Placement = link.Placement
    c.Label = link.Label
    c.IfcType = data["type"]
    if getattr(m, "Material", None) is not None:
        c.Material = m.Material
    c.IfcProperties = data["props"]
    for k, v in data["attrs"].items():
        if k in c.PropertiesList:
            setattr(c, k, v)
    c.GlobalId = data["guid"]
    c.addProperty("App::PropertyString", "NodusIfcName", "Parametrus", "Name in the IFC export")
    c.NodusIfcName = data["name"]
    return c


def export(objs, filename):
    """File > Export, type "IFC with Parametrus quantities": FreeCAD's IFC export of the selection without Parametrus' hidden
    helper objects, then names and base quantities completed (_complete_ifc)."""
    from importers import exportIFC
    objs = _exportable(objs)
    d = objs[0].Document if objs else App.ActiveDocument
    temps = []
    try:
        for i, o in enumerate(objs):
            if o.TypeId == "App::Link" and "NodusIfc" in o.PropertiesList:
                objs[i] = _clone_for_ifc(d, o)
                temps.append(objs[i])
        d.recompute()
        exportIFC.export(objs, filename)
        try:
            n = _complete_ifc(filename, d)
            App.Console.PrintMessage("Parametrus IFC export: %d parts with base quantities\n" % n)
        except Exception as e:
            App.Console.PrintWarning("Parametrus IFC export: base quantities not added (%s)\n" % e)
    finally:
        for c in temps:
            d.removeObject(c.Name)
    return len(objs)


def export_ifc(a):
    """Bridge command: exports the document (or the named objects) like File > Export > IFC with Parametrus quantities."""
    d = doc(a)
    objs = [find(d, n) for n in a["names"]] if a.get("names") else [o for o in d.Objects if not o.InList]
    return {"path": a["path"], "objects": export([o for o in objs if o is not None], a["path"])}


BRIDGE = sys.modules[__name__]

COMMANDS = {
    "ping": lambda a: {"bridge": VERSION, "freecad": ".".join(App.Version()[:3]), "gui": bool(App.GuiUp), "doc": doc_info(a)},
    "doc.info": doc_info,
    "doc.new": new_doc,
    "doc.save": save_doc,
    "doc.recompute": recompute,
    "beam": _owned(lambda a: member(a, "Beam"), redirect=True),
    "column": _owned(lambda a: member(a, "Column"), redirect=True),
    "member": _owned(lambda a: member(a, "Beam"), redirect=True),
    "polybeam": _owned(polybeam),
    "plate": _owned(plate),
    "solid": _owned(solid),
    "boolean": _owned(boolean),
    "list": list_objects,
    "details": object_details,
    "props.get": get_props,
    "props.set": set_prop,
    "delete": delete,
    "exists": lambda a: [find(doc(a), n) is not None for n in a.get("names", [])],
    "python": run_python,
    "selection": selection,
    "ifc.export": export_ifc,
    "cutplane": _owned(cutplane),
    "model.info": lambda a: parametrus_model.info(BRIDGE, a),
    "model.list": lambda a: parametrus_model.list_parts(BRIDGE, a),
    "model.get": lambda a: parametrus_model.get_parts(BRIDGE, a),
    "model.select": lambda a: parametrus_model.select(BRIDGE, a),
    "model.apply": lambda a: parametrus_model.apply(BRIDGE, a),
    "model.release": lambda a: parametrus_model.release(BRIDGE, a),
    "aet.info": parametrus_aet.available,
    "aet.bolts": _owned(lambda a: parametrus_aet.bolts(a, doc, find, _put_in_group, recompute_touched, unshare_fn=lambda d, o: unshare(d, o) if shared_link(o) else None, shared_fn=shared_link)),
}


# ---------------------------------------------------------------- no redraw while Parametrus builds

# Commands that change the model. In the GUI the first one of a solution stops the window from painting until the
# solution's "doc.recompute" (or FREEZE_IDLE seconds without such a command, e.g. a cancelled solution): otherwise the
# bridge's pump lets FreeCAD redraw the 3D view and the tree after every part and every bolt group.
WRITE_COMMANDS = {"beam", "column", "member", "polybeam", "plate", "solid", "boolean", "props.set", "delete", "aet.bolts", "cutplane", "model.apply"}
FREEZE_IDLE = 2.0
_frozen = None                # time of the last write command while the window does not paint
_last_end = 0.0               # end of the last command (any command: Parametrus is still solving while it sends some)
_busy = 0                     # commands running: FreeCAD's progress bar processes events (and timers) during long
                              # booleans and recomputes, so the idle timer must not count the command's own time


_frozen_widgets = []


def freeze_gui():
    global _frozen
    if not App.GuiUp:
        return
    import time
    if _frozen is None:
        try:
            from PySide import QtCore
            import FreeCADGui
            mw = FreeCADGui.getMainWindow()
            if mw.updatesEnabled():
                # the whole window: freezing only the 3D views and docks left the 3D view black (Windows, OpenGL) and
                # FreeCAD's own progress bar flickering in the status bar. The Parametrus progress is a window of its own.
                mw.setUpdatesEnabled(False)
                _frozen_widgets.append(mw)
            QtCore.QTimer.singleShot(int(FREEZE_IDLE * 1000), _thaw_when_idle)
        except Exception:
            return
    _frozen = time.time()


# ---------------------------------------------------------------- progress of the Parametrus solution (status bar)

_progress_bar = None
_progress_shown = False


def show_progress(p):
    """p = {"value", "max", "text"}: sent by Parametrus with every command of a solution (bridge 0.8.5)."""
    global _progress_bar, _progress_shown
    if not App.GuiUp or not isinstance(p, dict):
        return
    try:
        from PySide import QtGui, QtCore
        import FreeCADGui
        mw = FreeCADGui.getMainWindow()
        if _progress_bar is None:
            # own frameless tool window over the status bar: child windows keep painting while the main window is frozen
            _progress_bar = QtGui.QProgressBar(mw)
            _progress_bar.setWindowFlags(QtCore.Qt.Tool | QtCore.Qt.FramelessWindowHint | QtCore.Qt.WindowDoesNotAcceptFocus)
            _progress_bar.setAttribute(QtCore.Qt.WA_ShowWithoutActivating)
            _progress_bar.setUpdatesEnabled(True)     # created as a child of the frozen window, it inherited "no updates"
            _progress_bar.setFixedSize(420, 22)
        _progress_bar.setRange(0, max(int(p.get("max") or 0), 1))
        _progress_bar.setValue(min(int(p.get("value") or 0), _progress_bar.maximum()))
        _progress_bar.setFormat(str(p.get("text") or "Parametrus") + "  %p%")
        _progress_bar.setToolTip(str(p.get("text") or ""))
        if not _progress_shown:
            _progress_shown = True
            sb = mw.statusBar()
            corner = sb.mapToGlobal(QtCore.QPoint(sb.width(), sb.height() // 2))
            _progress_bar.move(corner.x() - _progress_bar.width() - 24, corner.y() - _progress_bar.height() // 2)
            _progress_bar.show()
            QtCore.QTimer.singleShot(int(FREEZE_IDLE * 1000), _hide_progress_when_idle)
    except Exception:
        pass


def progress_text(text):
    if _progress_shown:
        try:
            _progress_bar.setFormat(text)
            _progress_bar.repaint()
        except Exception:
            pass


def hide_progress():
    global _progress_shown
    if not _progress_shown:
        return
    _progress_shown = False
    try:
        _progress_bar.hide()
    except Exception:
        pass


def _hide_progress_when_idle():
    """Solution ended without a recompute (cancelled, nothing written) or Parametrus solves without FreeCAD for a while."""
    if not _progress_shown:
        return
    left = FREEZE_IDLE - idle_for()
    if left <= 0:
        hide_progress()
    else:
        from PySide import QtCore
        QtCore.QTimer.singleShot(int(left * 1000) + 50, _hide_progress_when_idle)


def idle_for():
    """Seconds since the last bridge command ended, 0 while one runs (timers fire inside long commands: FreeCAD's
    progress bar processes events during booleans and recomputes)."""
    return 0.0 if _busy else time.time() - _last_end


def thaw_gui():
    """Paints again (end of the solution); the window catches up with one redraw."""
    global _frozen
    if _frozen is None:
        return
    _frozen = None
    while _frozen_widgets:
        try:
            _frozen_widgets.pop().setUpdatesEnabled(True)
        except Exception:
            pass


def _thaw_when_idle():
    import time
    if _frozen is None:
        return
    left = FREEZE_IDLE - min(time.time() - _frozen, idle_for())
    if left <= 0:
        thaw_gui()
    else:
        from PySide import QtCore
        QtCore.QTimer.singleShot(max(int(left * 1000), 0) + 50, _thaw_when_idle)


def handle(line):
    global _busy, _last_end
    try:
        req = json.loads(line)
    except Exception as e:
        return {"id": None, "ok": False, "error": "Bad JSON: %s" % e}
    rid = req.get("id")
    try:
        fn = COMMANDS.get(req.get("cmd"))
        if fn is None:
            raise ValueError("Unknown command '%s'" % req.get("cmd"))
        write = req.get("cmd") in WRITE_COMMANDS
        if write:
            freeze_gui()
        if req.get("progress") is not None:
            show_progress(req["progress"])
        _busy += 1
        parametrus_aet.bridge_busy[0] += 1
        try:
            res = fn(req.get("args") or {})
        finally:
            _busy -= 1
            parametrus_aet.bridge_busy[0] -= 1
            _last_end = time.time()
            if write and _frozen is not None:
                freeze_gui()          # idle time counts from the end of the command
        return {"id": rid, "ok": True, "result": res}
    except Exception as e:
        App.Console.PrintLog("Parametrus bridge: " + traceback.format_exc() + "\n")
        return {"id": rid, "ok": False, "error": "%s: %s" % (type(e).__name__, e)}


# ---------------------------------------------------------------- server

def _log(text):
    """Report view (from any thread) and, with PARAMETRUS_BRIDGE_LOG set, a log file."""
    try:
        App.Console.PrintWarning(text + "\n")
    except Exception:
        pass
    path = (os.environ.get("PARAMETRUS_BRIDGE_LOG") or os.environ.get("NODUS_BRIDGE_LOG"))
    if path:
        with open(path, "a") as f:
            f.write(text + "\n")


class Server(object):
    def __init__(self, port=None, gui=None):
        self.port = port or default_port()
        self.gui = App.GuiUp if gui is None else gui
        self.sock = None
        self.running = False
        self.jobs = queue.Queue()
        self.timer = None

    def start(self):
        self.sock = _bind(self.port)
        self.running = True
        if self.gui:
            threading.Thread(target=self._accept_loop, daemon=True).start()
            from PySide import QtCore
            self.timer = QtCore.QTimer()
            self.timer.timeout.connect(self._pump)
            self.timer.start(15)
        try:
            parametrus_aet.install_observer()         # holes follow bolt groups changed by hand in AET
        except Exception as e:
            App.Console.PrintWarning("Parametrus bridge: %s\n" % e)
        App.Console.PrintMessage("Parametrus bridge %s listening on 127.0.0.1:%d\n" % (VERSION, self.port))

    def stop(self):
        self.running = False
        thaw_gui()
        if self.timer is not None:
            self.timer.stop()
        try:
            self.sock.shutdown(socket.SHUT_RDWR)   # Linux: close() alone leaves a blocked accept() holding the port
        except Exception:
            pass
        try:
            self.sock.close()
        except Exception:
            pass
        App.Console.PrintMessage("Parametrus bridge stopped\n")

    # GUI mode: socket threads hand lines to the main thread
    def _accept_loop(self):
        while self.running:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                break
            threading.Thread(target=self._client, args=(conn, self._dispatch_main), daemon=True).start()

    def _dispatch_main(self, line):
        box = {}
        ev = threading.Event()
        self.jobs.put((line, box, ev))
        ev.wait()
        return box["r"]

    def _pump(self):
        # Parametrus sends the next request right after each answer: wait a moment for it instead of returning to the
        # 15 ms timer (that latency per object made big graphs slow); give the GUI a turn at least every 0.3 s.
        import time
        t0 = time.time()
        try:
            line, box, ev = self.jobs.get_nowait()
            while True:
                try:
                    box["r"] = handle(line)
                finally:
                    ev.set()
                if time.time() - t0 > 0.3:
                    break
                line, box, ev = self.jobs.get(timeout=0.004)
        except queue.Empty:
            pass

    def _client(self, conn, dispatch):
        f = conn.makefile("rwb")
        try:
            for raw in f:
                line = raw.decode("utf-8").strip()
                if not line:
                    continue
                if line == "__quit__":
                    self.running = False
                    break
                resp = dispatch(line)
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
        except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
            pass    # Parametrus closed or switched the connection (normal, e.g. Parametrus closed or host switched)
        except Exception:
            _log("Parametrus bridge: connection error\n" + traceback.format_exc())
        finally:
            try:
                f.close()
                conn.close()
            except Exception:
                pass

    # console mode: one client after the other, commands run in this thread
    def serve_forever(self):
        if self.sock is None:
            self.gui = False
            self.start()
        while self.running:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                break
            self._client(conn, handle)
        self.stop()


def start(port=None):
    """Starts the bridge in the FreeCAD GUI (non-blocking)."""
    global _server
    if _server is not None and _server.running:
        App.Console.PrintMessage("Parametrus bridge already running on port %d\n" % _server.port)
        return _server
    _server = Server(port)
    _server.start()
    return _server


def stop():
    global _server
    if _server is not None:
        _server.stop()
        _server = None


def is_running():
    return _server is not None and _server.running
