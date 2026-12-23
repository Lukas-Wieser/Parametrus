# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Direct model access of the Parametrus bridge (commands model.*): read parts, select them, change them without a graph.
# Same commands and answers as freecad/ParametrusBridge/parametrus_model.py. The rules (what an agent may change,
# confirmation, limits) are in Parametrus (Core/Modeling/ModelActions.cs). `b` is the module bridge (it imports this file).
#
# A beam, column or plate made by Parametrus keeps its creation arguments (custom property parametrus_args). Changing
# profile or material builds its mesh again from these arguments. The id of a part is its Blender object name, so a new
# name is also a new id ("renamed" in the answer).

import fnmatch
import json

import bpy
from mathutils import Matrix, Vector

from . import profiles

ARGS = "parametrus_args"
INTERNAL = ("parametrus_", "nodus_", "Pset_", "Parametrus ", "ifc_type", "_RNA_UI", "cycles")
TOLERANCE = 0.5            # mm: moved further than this by hand = no longer where the creation arguments say
RESULTS = "Parametrus Results"
MAX_NAME = 63              # bytes


def keep_args(o, a, kind):
    """Remembers the creation arguments of a beam, column or plate (see above)."""
    text = json.dumps(dict({k: v for k, v in a.items() if k not in ("name", "owner", "group", "progress")}, _kind=kind), default=str)
    if o.get(ARGS) != text:
        o[ARGS] = text


def _args(o):
    try:
        return json.loads(o.get(ARGS) or "null")
    except ValueError:
        return None


def info(b, a):
    return {"name": "%s (%s)" % (bpy.data.filepath or "unsaved file", b.scene().name)}


# ---------------------------------------------------------------- which objects are parts

def _tools(b):
    """Objects that only cut or shape another one (boolean modifiers and the like)."""
    return {m.object.name for o in b.scene().objects for m in o.modifiers if getattr(m, "object", None) is not None}


def _is_part(o, tools):
    return (o.type in ("MESH", "CURVE") and o.name not in tools
            and all(c.name != RESULTS for c in o.users_collection))


def _parts(b):
    tools = _tools(b)
    return [o for o in b.scene().objects if _is_part(o, tools)]


def _kind(o):
    return (o.get("nodus_kind") or o.type).lower()


# ---------------------------------------------------------------- creation arguments and the part as it is now

def _corners(points):
    return [f(p[i] for p in points) for f in (min, max) for i in range(3)]


def _fixed(b, o, a):
    """None when profile and material can be changed, else the reason."""
    if a is None:
        return "only beams, columns and plates made by Parametrus (0.8.18 or newer) can change profile and material in Blender"
    edited = "the part was moved or edited in Blender after Parametrus made it"
    try:
        if o.modifiers:
            return "the part has modifiers"
        if "points" in a:
            t = profiles.plate_thickness(a.get("profile", "PL20"))
            pts, vec = profiles.plate_solid([tuple(p) for p in a["points"]], a.get("chamfers"), t, a.get("depth", "MIDDLE"),
                                            float(a.get("depth_offset", 0.0)))
            want = Matrix.Identity(4)
            box = _corners(list(pts) + [tuple(p[i] + vec[i] for i in range(3)) for p in pts])
        else:
            outer, _ = b.parse_profile(profiles.section_name(a.get("profile", "HEA300")))
            origin, u, v, w, length = profiles.member_frame(tuple(a["start"]), tuple(a["end"]), outer, **b._position(a))
            want = b.frame(b.V(origin), u, v)
            box = _corners([(p[0], p[1], 0.0) for p in outer] + [(outer[0][0], outer[0][1], length)])
        now = o.matrix_world
        if (now.to_translation() - want.to_translation()).length > TOLERANCE * b.S:
            return edited
        if any(abs(now[i][j] - want[i][j]) > 1e-4 for i in range(3) for j in range(3)):
            return edited
        have = _corners([[c / b.S for c in v.co] for v in o.data.vertices])
        return None if all(abs(p - q) <= TOLERANCE for p, q in zip(have, box)) else edited
    except Exception as e:
        return "the part cannot be built again (%s)" % e


def _attributes(o):
    res = {}
    for k in o.keys():
        v = o[k]
        if not k.startswith(INTERNAL) and isinstance(v, (bool, int, float, str)):
            res[k] = str(v)
    return res


def _origin(b, o):
    """The graph node that manages the part, else None."""
    tag = o.get(b.OWNER) or ""
    return tag if tag and not tag.startswith(b.FREE) else None


def _describe(b, objs):
    details = b.object_details({"names": [o.name for o in objs]}) if objs else []
    res = []
    for o, x in zip(objs, details):
        a = _args(o)
        fixed = _fixed(b, o, a)
        r = {"id": o.name, "type": _kind(o), "name": o.name, "profile": o.get("parametrus_profile"), "material": x.get("material"),
             "box": x.get("bbox"), "origin": _origin(b, o), "fixed": fixed, "props": _attributes(o)}
        if a is not None and fixed is None:
            if "points" in a:
                r["outline"] = a["points"]
            else:
                r["start"], r["end"] = a["start"], a["end"]
        res.append(r)
    return res


# ---------------------------------------------------------------- commands

def list_parts(b, a):
    """{"selected", "type", "name", "profile", "offset", "limit"} -> {"total", "parts"}"""
    def match(pattern, value):
        return not pattern or fnmatch.fnmatchcase((value or "").lower(), pattern.lower().replace("[", "[[]"))
    objs = [o for o in _parts(b) if (not a.get("selected") or o.select_get())
            and (not a.get("type") or _kind(o) == a["type"].lower())
            and match(a.get("name"), o.name) and match(a.get("profile"), o.get("parametrus_profile"))]
    offset = int(a.get("offset") or 0)
    return {"total": len(objs), "parts": _describe(b, objs[offset:offset + int(a.get("limit") or 50)])}


def _find(b, ids):
    parts = {o.name: o for o in _parts(b)}
    return [parts.get(n) for n in ids]


def get_parts(b, a):
    """{"ids": [...]} -> parts in the same order, None for unknown ids"""
    objs = _find(b, a["ids"])
    it = iter(_describe(b, [o for o in objs if o is not None]))
    return [next(it) if o is not None else None for o in objs]


def select(b, a):
    objs = [o for o in _find(b, a["ids"]) if o is not None]
    for o in b.scene().objects:
        if o.select_get():
            o.select_set(False)
    for o in objs:
        o.select_set(True)
    if objs:
        bpy.context.view_layer.objects.active = objs[0]
    return len(objs)


def release(b, a):
    """The node `owner` gives these parts up. The tag stays as "free:<owner>": no other node may take the part by its name."""
    n = 0
    for name in a.get("names", []):
        o = b.find(name)
        if o is not None and b.OWNER in o.keys() and o[b.OWNER] == a.get("owner"):
            o[b.OWNER] = b.FREE + a["owner"]
            n += 1
    return n


def _set(b, o, op):
    if op.get("profile") or op.get("material"):
        a = _args(o)
        why = _fixed(b, o, a)
        if why:
            raise ValueError("%s: %s" % (o.name, why))
        kind = a.pop("_kind", None) or "Beam"
        for k in ("profile", "material"):
            if op.get(k):
                a[k] = op[k]
        a["name"] = o.name
        a["label"] = None if b._base_name(o.name).startswith(kind + " ") else b._base_name(o.name)
        r = b.plate(a) if "points" in a else b.member(a, kind)
        o = b.find(r["name"])
    if op.get("name") and op["name"] != o.name:
        name = op["name"]
        if len(name.encode("utf-8")) > MAX_NAME:
            raise ValueError("'%s' is too long for a Blender name" % name)
        if bpy.data.objects.get(name) is not None:
            raise ValueError("another object is already named '%s'" % name)
        o.name = name
    return o


def _set_property(o, op):
    p = op["name"]
    if p.startswith(INTERNAL) or hasattr(o, p):
        raise ValueError("'%s' is a property of Blender itself; only attributes can be set" % p)
    o[p] = op.get("value")


def _create(b, op):
    a = {"material": op.get("material"), "label": op.get("name")}
    if op["kind"] == "create_plate":
        a.update(points=op["outline"], profile="PL%g" % float(op["thickness"]))
        return b.plate(a)["name"]
    a.update(start=op["start"], end=op["end"], profile=op["profile"])
    return b.member(a, "Beam" if op["kind"] == "create_beam" else "Column")["name"]


def _undo_step(label):
    """Blender's undo steps are states: one before the change and one after it, so Ctrl+Z takes exactly the change back."""
    try:
        with _window():
            return "FINISHED" in bpy.ops.ed.undo_push(message=label[:MAX_NAME])
    except Exception:
        return False


def _undo():
    try:
        with _window():
            return "FINISHED" in bpy.ops.ed.undo()
    except Exception:
        return False


def _window():
    """The bridge runs in a timer, where no window is active; operators need one."""
    windows = bpy.context.window_manager.windows
    return bpy.context.temp_override(window=windows[0]) if len(windows) else bpy.context.temp_override()


def apply(b, a):
    """{"label", "ops": [...]}: all ops in one undo step; an error takes the whole step back where Blender can undo."""
    label = a.get("label") or "Parametrus agent"
    if bpy.context.mode != "OBJECT":
        raise ValueError("Blender is in edit mode; switch to object mode first")
    before = _undo_step("Before " + label)
    created, renamed, done = [], {}, 0
    try:
        for op in a["ops"]:
            if op["kind"].startswith("create_"):
                created.append(_create(b, op))
                b.find(created[-1])[b.OWNER] = b.FREE
            else:
                for old in op["ids"]:
                    o = _find(b, [renamed.get(old, old)])[0]
                    if o is None:
                        raise ValueError("Part '%s' not found" % old)
                    if op["kind"] == "delete":
                        b._remove(o)
                        continue
                    if op["kind"] == "set":
                        o = _set(b, o, op)
                    elif op["kind"] == "set_property":
                        _set_property(o, op)
                    else:
                        raise ValueError("Unknown operation '%s'" % op["kind"])
                    if o.name != old:
                        renamed[old] = o.name
            done += 1
        bpy.context.view_layer.update()
        _undo_step(label)
        return {"applied": done, "created": created, "renamed": renamed, "error": None}
    except Exception as e:
        bpy.context.view_layer.update()
        back = before and _undo_step(label) and _undo()
        return {"applied": 0 if back else done, "created": [] if back else created, "renamed": {} if back else renamed,
                "error": str(e), "rolled_back": bool(back)}
