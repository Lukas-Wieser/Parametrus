# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Direct model access of the Parametrus bridge (commands model.*): read parts, select them, change them without a graph.
# The rules (what an agent may change, confirmation, limits) are in Parametrus (Core/Modeling/ModelActions.cs); this file
# only reads and writes. `b` is the module parametrus_bridge (passed in, it imports this file).
#
# A beam, column or plate made by Parametrus keeps its creation arguments (property ParametrusArgs). Changing profile or
# material builds the part again from these arguments under the same name, so everything that refers to it stays.

import fnmatch
import json

import FreeCAD as App

import parametrus_aet
import parametrus_profiles as profiles

ARGS = "ParametrusArgs"
INTERNAL = {"ParametrusOwner", ARGS, "ParametrusUnshared", "ParametrusReplaces", "NodusShareKey", "NodusProfile", "ParametrusSectionView"}
TOLERANCE = 0.5            # mm: moved further than this by hand = no longer where the creation arguments say
BOOLEANS = ("Part::Cut", "Part::Fuse", "Part::Common", "Part::MultiFuse", "Part::MultiCommon", "Part::Compound",
            "Part::Extrusion", "Part::Mirroring", "PartDesign::Body")


def keep_args(o, a, ifc):
    """Remembers the creation arguments of a beam, column or plate (see above)."""
    text = json.dumps(dict({k: v for k, v in a.items() if k not in ("name", "owner", "group", "progress")}, _ifc=ifc), default=str)
    if ARGS not in o.PropertiesList:
        o.addProperty("App::PropertyString", ARGS, "Parametrus", "Arguments this part was made with")
        o.setEditorMode(ARGS, 2)
    if getattr(o, ARGS) != text:
        setattr(o, ARGS, text)


def _args(o):
    if ARGS not in o.PropertiesList:
        return None
    try:
        return json.loads(o.getPropertyByName(ARGS) or "null")
    except ValueError:
        return None


def document():
    d = App.ActiveDocument
    if d is None:
        raise ValueError("no document is open in FreeCAD")
    return d


def info(b, a):
    d = document()
    return {"name": d.FileName or d.Name}


# ---------------------------------------------------------------- which objects are parts

def _is_part(o):
    if parametrus_aet.is_bolt_group(o):
        return True
    if o.isDerivedFrom("App::DocumentObjectGroup") or "NodusShareKey" in o.PropertiesList or "NodusGroupOwner" in o.PropertiesList:
        return False                       # folders, hidden masters of shared members
    if o.TypeId != "App::Link" and "Shape" not in o.PropertiesList:
        return False
    for x in o.InList:                     # section, outline, cutting body, input of a boolean, screw of a bolt group ...
        if x.TypeId in BOOLEANS or (parametrus_aet.is_bolt_group(x) and o in x.Group):
            return False
        if getattr(x, "Base", None) is o or getattr(x, "Tool", None) is o:
            return False
        if o in (getattr(x, "Subtractions", None) or []) or o in (getattr(x, "Additions", None) or []):
            return False
    return True


def _kind(b, o):
    if parametrus_aet.is_bolt_group(o):
        return "bolts"
    ifc = getattr(b._target(o), "IfcType", "") or ""
    return ifc.lower() if ifc and ifc != "Undefined" else o.TypeId.split("::")[-1].lower()


def _profile(b, o):
    t = b._target(o)
    base = getattr(t, "Base", None)
    if base is not None and b._profile_name(base):
        return b._profile_name(base)
    if "NodusProfile" in t.PropertiesList:
        return t.NodusProfile
    a = _args(o)
    return a.get("profile") if a else None


# ---------------------------------------------------------------- creation arguments and the part as it is now

def _near(p, q):
    return (App.Vector(*p) - App.Vector(*q)).Length <= TOLERANCE


def _fixed(b, o, a):
    """None when profile and material can be changed, else the reason."""
    if a is None:
        return "only beams, columns and plates made by Parametrus (0.8.18 or newer) can change profile and material in FreeCAD"
    t = b._target(o)
    edited = "the part was moved or edited in FreeCAD after Parametrus made it"
    try:
        if "points" in a:
            if o.Placement.Base.Length > TOLERANCE or not o.Placement.Rotation.isSame(App.Rotation(), 1e-5):
                return edited
            pts, vec = profiles.plate_solid([tuple(p) for p in a["points"]], a.get("chamfers"), profiles.plate_thickness(a.get("profile", "PL20")),
                                            a.get("depth", "MIDDLE"), float(a.get("depth_offset", 0.0)))
            box = t.Base.Shape.BoundBox
            lo = [min(p[i] for p in pts) for i in range(3)]
            hi = [max(p[i] for p in pts) for i in range(3)]
            same = _near(lo, (box.XMin, box.YMin, box.ZMin)) and _near(hi, (box.XMax, box.YMax, box.ZMax))
            return None if same and abs(float(t.Height) - App.Vector(*vec).Length) <= TOLERANCE else edited
        prof = b.parse_profile(a.get("profile", "HEA300"))
        origin, u, v, w, length = profiles.member_frame(tuple(a["start"]), tuple(a["end"]), b._outer_loop(prof, t.Base), **b._position(a))
        want = b.placement(list(origin), list(u), list(v))
        same = (o.Placement.Base - want.Base).Length <= TOLERANCE and o.Placement.Rotation.isSame(want.Rotation, 1e-4)
        return None if same and abs(float(t.Height) - length) <= TOLERANCE and b._profile_name(t.Base) == prof[2] else edited
    except Exception as e:
        return "the part cannot be built again (%s)" % e


def _origin(b, o):
    """The graph node that manages the part, else None."""
    tag = o.getPropertyByName(b.OWNER) if b.OWNER in o.PropertiesList else ""
    return tag if tag and not tag.startswith(b.FREE) else None


def _describe(b, o, detail):
    a = _args(o)
    fixed = _fixed(b, o, a)
    r = {"id": o.Name, "type": _kind(b, o), "name": o.Label, "profile": _profile(b, o), "material": (detail or {}).get("material"),
         "box": (detail or {}).get("bbox"), "origin": _origin(b, o),
         "fixed": fixed}
    if a is not None and fixed is None:
        if "points" in a:
            r["outline"] = a["points"]
        else:
            r["start"], r["end"] = a["start"], a["end"]
    props = {}
    for p in o.PropertiesList:
        if p not in INTERNAL and o.getGroupOfProperty(p) == "Parametrus":
            props[p] = str(getattr(o, p))
    r["props"] = props
    return r


# ---------------------------------------------------------------- commands

def _describe_all(b, d, objs):
    details = b.object_details({"doc": d.Name, "names": [o.Name for o in objs]}) if objs else []
    return [_describe(b, o, x) for o, x in zip(objs, details)]


def _selected(b):
    if not App.GuiUp:
        return []
    import FreeCADGui
    res = []
    def add(o):
        if o.isDerivedFrom("App::DocumentObjectGroup"):
            for x in o.Group:
                add(x)
        elif o not in res:
            res.append(o)
    for o in FreeCADGui.Selection.getSelection(document().Name):
        add(o)
    return res


def list_parts(b, a):
    """{"selected", "type", "name", "profile", "offset", "limit"} -> {"total", "parts"}"""
    d = document()
    objs = [o for o in (_selected(b) if a.get("selected") else d.Objects) if _is_part(o)]
    def match(pattern, value):
        return not pattern or fnmatch.fnmatchcase((value or "").lower(), pattern.lower().replace("[", "[[]"))
    if a.get("type"):
        objs = [o for o in objs if _kind(b, o) == a["type"].lower()]
    objs = [o for o in objs if match(a.get("name"), o.Label)]
    if a.get("profile"):
        objs = [o for o in objs if match(a["profile"], _profile(b, o))]
    offset = int(a.get("offset") or 0)
    page = objs[offset:offset + int(a.get("limit") or 50)]
    return {"total": len(objs), "parts": _describe_all(b, d, page)}


def _part(d, name):
    o = d.getObject(name)
    return o if o is not None and _is_part(o) else None


def get_parts(b, a):
    """{"ids": [...]} -> parts in the same order, None for unknown ids"""
    d = document()
    objs = [_part(d, n) for n in a["ids"]]
    known = _describe_all(b, d, [o for o in objs if o is not None])
    it = iter(known)
    return [next(it) if o is not None else None for o in objs]


def select(b, a):
    if not App.GuiUp:
        raise ValueError("FreeCAD runs without a window")
    import FreeCADGui
    d = document()
    objs = [o for o in (_part(d, n) for n in a["ids"]) if o is not None]
    FreeCADGui.Selection.clearSelection()
    for o in objs:
        FreeCADGui.Selection.addSelection(o)
    return len(objs)


def release(b, a):
    """The node `owner` gives these parts up. The tag stays as "free:<owner>": no other node may take the part by its name."""
    d = b.doc(a, create=False)
    n = 0
    for name in a.get("names", []):
        o = b.find(d, name)
        if o is not None and b.OWNER in o.PropertiesList and o.getPropertyByName(b.OWNER) == a.get("owner"):
            setattr(o, b.OWNER, b.FREE + a["owner"])
            n += 1
    return n


def _set(b, d, o, op):
    a = _args(o)
    if op.get("profile") or op.get("material"):
        why = _fixed(b, o, a)
        if why:
            raise ValueError("%s: %s" % (o.Label, why))
        a = dict(a)
        ifc = a.pop("_ifc", None) or "Beam"
        plate = "points" in a
        old = a.get("profile")
        if op.get("profile"):
            a["profile"] = op["profile"]
            if plate:
                profiles.plate_thickness(op["profile"])
            else:
                b.parse_profile(op["profile"])
        if op.get("material"):
            a["material"] = op["material"]
        # an automatic label ("Beam HEA200") follows the profile
        auto = ("Plate %s" % old) if plate else "%s %s" % (a.get("ifcType") or ifc, b.parse_profile(old)[2])
        a["label"] = o.Label if o.Label.rstrip("0123456789") != auto.rstrip("0123456789") and o.Label != auto else None
        a.update(name=o.Name, doc=d.Name, share=o.TypeId == "App::Link")
        r = b.plate(a) if plate else b.member(a, ifc)
        o = d.getObject(r["name"])
    if op.get("name"):
        o.Label = op["name"]
        a = _args(o)
        if a is not None:
            ifc = a.pop("_ifc", None)
            a["label"] = op["name"]
            keep_args(o, a, ifc)
    return o


def _set_property(b, d, o, op):
    p = op["name"]
    if p in o.PropertiesList and o.getGroupOfProperty(p) != "Parametrus":
        raise ValueError("'%s' is a property of FreeCAD itself; only attributes can be set" % p)
    b.set_prop({"doc": d.Name, "name": o.Name, "prop": p, "value": op.get("value"), "create": True})


def _run(b, d, op, created, changed):
    kind = op["kind"]
    before = len(created)
    if kind in ("create_beam", "create_column"):
        a = {k: op[k] for k in ("start", "end", "profile", "material") if op.get(k) is not None}
        a.update(doc=d.Name, label=op.get("name"))
        created.append(b.member(a, "Beam" if kind == "create_beam" else "Column")["name"])
    elif kind == "create_plate":
        created.append(b.plate({"doc": d.Name, "points": op["outline"], "profile": "PL%g" % float(op["thickness"]),
                                "material": op.get("material"), "label": op.get("name")})["name"])
    else:
        for name in op["ids"]:
            o = _part(d, name)
            if o is None:
                raise ValueError("Part '%s' not found" % name)
            if kind == "set":
                o = _set(b, d, o, op)
            elif kind == "set_property":
                _set_property(b, d, o, op)
            elif kind == "delete":
                b._remove(d, o)
                continue
            else:
                raise ValueError("Unknown operation '%s'" % kind)
            changed.add(o.Name)
    for name in created[before:]:
        b._tag(d.getObject(name), b.FREE)


def apply(b, a):
    """{"label", "ops": [...]}: all ops in one undo step; an error takes the whole step back."""
    d = document()
    d.UndoMode = 1
    created, changed = [], set()
    d.openTransaction(a.get("label") or "Parametrus agent")
    try:
        for op in a["ops"]:
            _run(b, d, op, created, changed)
        b.recompute({"doc": d.Name})
        for name in created + sorted(changed):
            o = d.getObject(name)
            if o is not None and "Invalid" in o.State:
                raise ValueError("%s cannot be computed" % o.Label)
        d.commitTransaction()
    except Exception as e:
        d.abortTransaction()
        d.recompute()
        return {"applied": 0, "created": [], "error": str(e), "rolled_back": True}
    return {"applied": len(a["ops"]), "created": created, "error": None}
