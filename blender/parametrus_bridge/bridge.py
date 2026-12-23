# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Parametrus bridge for Blender
# JSON-over-TCP server that lets Parametrus create, change, query and delete objects in the running Blender.
# One request per line: {"id":1,"cmd":"beam","args":{...}} -> {"id":1,"ok":true,"result":...} / {"ok":false,"error":"..."}
#
# GUI: the socket runs in threads, commands run on Blender's main thread (bpy.app.timers).
# Background (blender -b --python ...): serve_forever() handles commands in the main thread.
# Listens on 127.0.0.1 only. Port: env PARAMETRUS_BLENDER_PORT or 47801.
#
# Units: Parametrus works in millimetres, Blender in metres (scene unit scale 1). Everything crossing the bridge
# is in mm; SCALE converts (env PARAMETRUS_BLENDER_SCALE, default 0.001 = 1 mm -> 0.001 m).

import fnmatch
import json
import math
import os
import queue
import socket
import sys
import threading
import traceback

import bpy
import bmesh
from mathutils import Matrix, Vector

from . import profiles
from . import ifc as parametrus_ifc
from . import model

VERSION = "0.8.18"
DEFAULT_PORT = 47801
COLLECTION = "Parametrus"
_server = None


def default_port():
    try:
        return int(os.environ.get("PARAMETRUS_BLENDER_PORT", os.environ.get("NODUS_BLENDER_PORT", DEFAULT_PORT)))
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
                        return "%s (PID %s%s)" % (name, pid, ", this %s" % "Blender" if pid == str(os.getpid()) else "")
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
        raise OSError(e.errno, "port %d is already in use%s. Is another Blender with the Parametrus bridge running? "
                      "Close it, or use another port (env PARAMETRUS_BLENDER_PORT here and in Parametrus)." % (port, " by " + who if who else ""))


def _scale():
    try:
        return float(os.environ.get("PARAMETRUS_BLENDER_SCALE", os.environ.get("NODUS_BLENDER_SCALE", "0.001")))
    except ValueError:
        return 0.001


S = _scale()


# ---------------------------------------------------------------- helpers

def V(p):
    """mm list -> Blender vector (m)."""
    return Vector((float(p[0]) * S, float(p[1]) * S, float(p[2]) * S))


def L(v):
    """Blender vector (m) -> mm list."""
    return [v.x / S, v.y / S, v.z / S]


def D(v):
    """direction list (no scaling)"""
    return Vector((float(v[0]), float(v[1]), float(v[2])))


def scene():
    return bpy.context.scene


def collection():
    sc = scene()
    c = bpy.data.collections.get(COLLECTION)
    if c is None:
        c = bpy.data.collections.new(COLLECTION)
    if c.name not in sc.collection.children:
        sc.collection.children.link(c)
    return c


def find(name):
    if not name:
        return None
    if "#" in name:
        name = name.split("#", 1)[1]
    return bpy.data.objects.get(name)


def info(o):
    r = {"doc": scene().name, "name": o.name, "label": o.name, "type": o.type}
    kind = o.get("nodus_kind")
    if kind:
        r["kind"] = kind
    return r


def frame(origin, xaxis, yaxis):
    """4x4 matrix with local X/Y = xaxis/yaxis at origin (origin in m)."""
    x = Vector(xaxis).normalized()
    z = x.cross(Vector(yaxis)).normalized()
    y = z.cross(x).normalized()
    m = Matrix.Identity(4)
    for i in range(3):
        m[i][0], m[i][1], m[i][2], m[i][3] = x[i], y[i], z[i], origin[i]
    return m


def plane_matrix(pl):
    if not pl:
        return Matrix.Identity(4)
    return frame(V(pl["o"]), D(pl["x"]), D(pl["y"]))


def matrix_plane(m):
    return {"o": L(m.to_translation()), "x": list(m.col[0].to_3d().normalized()), "y": list(m.col[1].to_3d().normalized())}


def parse_profile(text):
    """(outer loop, inner loop or None) in mm from the shared section table (profiles.section)."""
    return profiles.member_section(text)


# ---------------------------------------------------------------- mesh building

def prism_mesh(name, outer, inner, length, zscale=True):
    """Prism along local Z from 2D loops (mm) and length (m). Inner loop needs the same vertex count as outer."""
    bm = bmesh.new()
    def ring(loop, z):
        return [bm.verts.new((x * S, y * S, z)) for x, y in loop]
    o0, o1 = ring(outer, 0.0), ring(outer, length)
    n = len(outer)
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((o0[i], o0[j], o1[j], o1[i]))
    if inner:
        i0, i1 = ring(inner, 0.0), ring(inner, length)
        for i in range(n):
            j = (i + 1) % n
            bm.faces.new((i0[j], i0[i], i1[i], i1[j]))
            bm.faces.new((o0[j], o0[i], i0[i], i0[j]))      # bottom ring
            bm.faces.new((o1[i], o1[j], i1[j], i1[i]))      # top ring
    else:
        bm.faces.new(list(reversed(o0)))
        bm.faces.new(o1)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    return me


def polygon_prism_mesh(name, pts, vec):
    """Extrusion of a closed planar polygon (world mm points) along vec (mm). Mesh in world coordinates."""
    bm = bmesh.new()
    base = [bm.verts.new(V(p)) for p in pts]
    off = Vector((vec[0] * S, vec[1] * S, vec[2] * S))
    top = [bm.verts.new(v.co + off) for v in base]
    n = len(base)
    bm.faces.new(base)
    bm.faces.new(list(reversed(top)))
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((base[i], base[j], top[j], top[i]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    return me


def rings_mesh(name, outer_rings, inner_rings=None):
    """Solid mesh through rings of world points (mm): outer surface, optional inner surface, end caps."""
    bm = bmesh.new()
    def verts(ring):
        return [bm.verts.new(V(p)) for p in ring]
    O = [verts(r) for r in outer_rings]
    I = [verts(r) for r in inner_rings] if inner_rings else None
    n = len(O[0])
    for k in range(len(O) - 1):
        for i in range(n):
            j = (i + 1) % n
            bm.faces.new((O[k][i], O[k][j], O[k + 1][j], O[k + 1][i]))
            if I:
                bm.faces.new((I[k][j], I[k][i], I[k + 1][i], I[k + 1][j]))
    if I:
        for k, rev in ((0, True), (len(O) - 1, False)):
            for i in range(n):
                j = (i + 1) % n
                q = (O[k][j], O[k][i], I[k][i], I[k][j])
                bm.faces.new(q if rev else tuple(reversed(q)))
    else:
        bm.faces.new(list(reversed(O[0])))
        bm.faces.new(O[-1])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    return me


def empty_scene():
    """Empty start scene for Parametrus: removes the default objects (cube, camera, light) and their data."""
    for o in list(bpy.data.objects):
        bpy.data.objects.remove(o, do_unlink=True)
    for coll in (bpy.data.meshes, bpy.data.cameras, bpy.data.lights, bpy.data.materials):
        for d in list(coll):
            if d.users == 0:
                coll.remove(d)
    return doc_info({})


def _upsert(a, name, data, kind, matrix=None):
    """Creates the object or swaps its data, keeps name/collection; old mesh data is freed."""
    o = find(a.get("name"))
    if o is not None and o.type != ("MESH" if isinstance(data, bpy.types.Mesh) else "CURVE"):
        _remove(o)
        o = None
    if o is None:
        o = bpy.data.objects.new(a.get("label") or name, data)
        collection().objects.link(o)
    elif o.data != data:
        old = o.data
        o.data = data
        if old is not None and old.users == 0:
            (bpy.data.meshes if isinstance(old, bpy.types.Mesh) else bpy.data.curves).remove(old)
        if a.get("label") and _base_name(o.name) != a["label"]:
            o.name = a["label"]                 # Blender adds .001 etc. if the name is taken
    mw = matrix if matrix is not None else Matrix.Identity(4)
    if any(abs(a1 - b1) > 1e-9 for r1, r2 in zip(o.matrix_world, mw) for a1, b1 in zip(r1, r2)):
        o.matrix_world = mw
    if o.get("nodus_kind") != kind:
        o["nodus_kind"] = kind
    _apply_common(o, a)
    return info(o)


def _base_name(name):
    """'Beam HEA200.002' -> 'Beam HEA200'"""
    head, dot, tail = name.rpartition(".")
    return head if dot and tail.isdigit() and len(tail) == 3 else name


def _remove(o):
    data = o.data
    bpy.data.objects.remove(o, do_unlink=True)
    try:
        if data is not None and data.users == 0:
            if isinstance(data, bpy.types.Mesh):
                bpy.data.meshes.remove(data)
            elif isinstance(data, bpy.types.Curve):
                bpy.data.curves.remove(data)
    except Exception:
        pass


def material(name, color=None):
    m = bpy.data.materials.get(name)
    if m is None:
        m = bpy.data.materials.new(name)
        m.use_nodes = True
    if color:
        c = (color[0] / 255.0, color[1] / 255.0, color[2] / 255.0, 1.0)
        m.diffuse_color = c
        bsdf = m.node_tree.nodes.get("Principled BSDF") if m.use_nodes and m.node_tree else None
        if bsdf is not None:
            bsdf.inputs["Base Color"].default_value = c
    return m


def _apply_common(o, a):
    if a.get("material") and o.data is not None and hasattr(o.data, "materials"):
        m = material(a["material"], a.get("color"))
        if len(o.data.materials) == 0:
            o.data.materials.append(m)
        elif o.data.materials[0] != m:
            o.data.materials[0] = m
    elif a.get("color") and o.data is not None and hasattr(o.data, "materials"):
        c = a["color"]
        m = material("Parametrus %02X%02X%02X" % (int(c[0]), int(c[1]), int(c[2])), c)
        if len(o.data.materials) == 0:
            o.data.materials.append(m)
        elif o.data.materials[0] != m:
            o.data.materials[0] = m
    for k, v in (a.get("props") or {}).items():
        if o.get(k) != v:
            o[k] = v


def _table_area(name):
    """Cross-section area of a table profile with root radii (producer tables), else None (modelled polygon)."""
    try:
        sec = profiles.resolve(name)
        return profiles.area(sec) if sec is not None else None
    except Exception:
        return None


def _ifc_props(o, ifc, profile, quantities, a):
    """IFC data as custom properties, same sets and values (SI units) as the FreeCAD bridge (see ifc.py):
    ifc_type = IfcBeam / IfcColumn / IfcPlate, one dictionary per property set (Pset_BeamCommon, Parametrus Common,
    Parametrus Quantity)."""
    sets = parametrus_ifc.plain(parametrus_ifc.psets(ifc, profile, a.get("material") or "", quantities, a.get("props")))
    if o.get("ifc_type") != "Ifc" + ifc:
        o["ifc_type"] = "Ifc" + ifc
    for old in [k for k in o.keys() if k.startswith("Pset_") and k not in sets]:
        del o[old]
    for name, vals in sets.items():
        cur = o.get(name)
        if not hasattr(cur, "to_dict") or cur.to_dict() != vals:
            o[name] = vals


def _position(a):
    return dict(rotation=a.get("rotation", "TOP"), rotation_offset=float(a.get("rotation_offset", 0.0)),
                plane=a.get("plane", "MIDDLE"), plane_offset=float(a.get("plane_offset", 0.0)),
                depth=a.get("depth", "MIDDLE"), depth_offset=float(a.get("depth_offset", 0.0)))


def _auto_label(a, kind, text):
    a = dict(a)
    old = find(a.get("name"))
    if not a.get("label") and (old is None or old.name.startswith(kind + " ")):
        a["label"] = "%s %s" % (kind, text)       # automatic name follows the profile
    return a


_shared = {}


def _shared_mesh(key, make):
    """Mesh data shared by identical members (linked duplicates): built once, used by every object with the same key."""
    name = _shared.get(key)
    me = bpy.data.meshes.get(name) if name else None
    if me is None or me.get("parametrus_share") != key:
        me = make()
        me["parametrus_share"] = key
        _shared[key] = me.name
    return me


def member(a, kind):
    """Beam/column: section from the shared table, placed by profiles.member_frame (same rules as Tekla).
    With "share" (default) identical members use the same mesh data."""
    prof = profiles.section_name(a.get("profile", "HEA300"))
    outer, inner = parse_profile(prof)
    o_mm, u, v, w, length = profiles.member_frame(tuple(a["start"]), tuple(a["end"]), outer, **_position(a))
    m = frame(V(o_mm), u, v)
    if a.get("share", True):
        key = json.dumps([prof, "start", round(length, 4), a.get("material") or "", a.get("color") or ""], default=str)
        me = _shared_mesh(key, lambda: prism_mesh(prof, outer, inner, length * S))
    else:
        me = prism_mesh(prof, outer, inner, length * S)
    r = _upsert(_auto_label(a, kind, prof), kind, me, kind, m)
    o = find(r["name"])
    o["parametrus_profile"] = prof
    _ifc_props(o, a.get("ifcType") or kind, prof,
               parametrus_ifc.member_quantities(parametrus_ifc.section_values(outer, inner, _table_area(prof)), length, a.get("material")), a)
    model.keep_args(o, a, kind)
    return r


def polybeam(a):
    prof = profiles.section_name(a.get("profile", "HEA300"))
    outer, inner = parse_profile(prof)
    rings, inner_rings = profiles.polybeam_rings([tuple(p) for p in a["points"]], outer, inner, float(a.get("radius", 0.0)), **_position(a))
    me = rings_mesh(prof, rings, inner_rings)
    r = _upsert(_auto_label(a, "PolyBeam", prof), "PolyBeam", me, "PolyBeam")
    o = find(r["name"])
    o["parametrus_profile"] = prof
    pts = [tuple(p) for p in a["points"]]
    length = sum(math.sqrt(sum((q[k] - p[k]) ** 2 for k in range(3))) for p, q in zip(pts, pts[1:]))
    surface = sum(f.area for f in o.data.polygons) / (S ** 2)
    _ifc_props(o, a.get("ifcType") or "Beam", prof,
               parametrus_ifc.member_quantities(parametrus_ifc.section_values(outer, inner, _table_area(prof)), length,
                                           a.get("material"), surface=surface), a)
    return r


def plate(a):
    """Contour plate: outline with chamfers, thickness from the profile (PL20), placed by profiles.plate_solid."""
    prof = a.get("profile", "PL20")
    t = profiles.plate_thickness(prof)
    base, vec = profiles.plate_solid([tuple(p) for p in a["points"]], a.get("chamfers"), t, a.get("depth", "MIDDLE"), float(a.get("depth_offset", 0.0)))
    me = polygon_prism_mesh("Plate", base, vec)
    r = _upsert(_auto_label(a, "Plate", prof), "Plate", me, "Plate")
    o = find(r["name"])
    o["parametrus_profile"] = prof
    _ifc_props(o, a.get("ifcType") or "Plate", prof, parametrus_ifc.plate_quantities(base, t, a.get("material")), a)
    model.keep_args(o, a, "Plate")
    return r


def solid(a):
    kind = a["kind"]
    m = plane_matrix(a.get("plane"))
    bm = bmesh.new()
    if kind == "box":
        x, y, z = float(a["x"]) * S, float(a["y"]) * S, float(a["z"]) * S
        bmesh.ops.create_cube(bm, size=1.0)
        bmesh.ops.scale(bm, vec=(x, y, z), verts=bm.verts)
        bmesh.ops.translate(bm, vec=(x / 2, y / 2, z / 2), verts=bm.verts)
    elif kind == "cylinder":
        r, h = float(a["radius"]) * S, float(a["height"]) * S
        bmesh.ops.create_cone(bm, cap_ends=True, segments=48, radius1=r, radius2=r, depth=h)
        bmesh.ops.translate(bm, vec=(0, 0, h / 2), verts=bm.verts)
    elif kind == "sphere":
        bmesh.ops.create_uvsphere(bm, u_segments=48, v_segments=24, radius=float(a["radius"]) * S)
    elif kind == "extrude":
        bm.free()
        pts = a["points"]
        if (V(pts[0]) - V(pts[-1])).length < 1e-12:
            pts = pts[:-1]
        return _upsert(a, "Extrude", polygon_prism_mesh("Extrude", pts, a["direction"]), "Extrude")
    elif kind == "polyline":
        bm.free()
        cu = bpy.data.curves.new("Polyline", "CURVE")
        cu.dimensions = "3D"
        sp = cu.splines.new("POLY")
        sp.points.add(len(a["points"]) - 1)
        for i, p in enumerate(a["points"]):
            v = V(p)
            sp.points[i].co = (v.x, v.y, v.z, 1.0)
        return _upsert(a, "Polyline", cu, "Polyline")
    else:
        bm.free()
        raise ValueError("Unknown solid kind '%s'" % kind)
    me = bpy.data.meshes.new(kind.capitalize())
    bm.to_mesh(me)
    bm.free()
    return _upsert(a, kind.capitalize(), me, kind.capitalize(), m)


def boolean(a):
    ops = {"cut": "DIFFERENCE", "fuse": "UNION", "union": "UNION", "common": "INTERSECT", "intersect": "INTERSECT"}
    op = a.get("op", "cut").lower()
    if op not in ops:
        raise ValueError("Unknown boolean '%s' (cut, fuse, common)" % op)
    base, tool = find(a["a"]), find(a["b"])
    if base is None or tool is None:
        raise ValueError("Boolean: object not found")
    if base.type != "MESH" or tool.type != "MESH":
        raise ValueError("Boolean needs two mesh objects")
    # result = evaluated copy of A with the modifier applied; A and B stay (hidden) so the graph can update them
    tmp = base.modifiers.new("ParametrusBoolean", "BOOLEAN")
    tmp.operation = ops[op]
    tmp.object = tool
    tmp.solver = "EXACT"
    dg = bpy.context.evaluated_depsgraph_get()
    dg.update()
    ev = base.evaluated_get(dg)
    me = bpy.data.meshes.new_from_object(ev)
    base.modifiers.remove(tmp)
    me.transform(base.matrix_world)
    base.hide_set(True) if bpy.context.view_layer.objects.get(base.name) else None
    tool.hide_set(True) if bpy.context.view_layer.objects.get(tool.name) else None
    base.hide_render = tool.hide_render = True
    a = dict(a)
    if not a.get("label") and not a.get("name"):
        a["label"] = op.capitalize()
    r = _upsert(a, op.capitalize(), me, "Boolean")
    o = find(r["name"])
    if base.data and len(base.data.materials) and len(o.data.materials) == 0:
        o.data.materials.append(base.data.materials[0])
    return r


# ---------------------------------------------------------------- query

def to_json(v, depth=0):
    if v is None or isinstance(v, (bool, int, float, str)):
        return v
    if isinstance(v, Vector):
        return {"$v": L(v.to_3d())} if len(v) >= 3 else list(v)
    if isinstance(v, Matrix):
        return {"$pl": matrix_plane(v)}
    if isinstance(v, bpy.types.Object):
        return {"$obj": info(v)}
    if isinstance(v, bpy.types.ID):
        return v.name
    if hasattr(v, "to_list"):
        return v.to_list()
    if isinstance(v, (list, tuple)) and depth < 3:
        return [to_json(x, depth + 1) for x in v]
    if hasattr(v, "__len__") and hasattr(v, "__getitem__") and depth < 3:
        try:
            return [to_json(x, depth + 1) for x in v]
        except Exception:
            pass
    if isinstance(v, dict) and depth < 3:
        return {str(k): to_json(x, depth + 1) for k, x in v.items()}
    return str(v)


def from_json(v):
    if isinstance(v, dict):
        if "$v" in v:
            return V(v["$v"])
        if "$pl" in v:
            return plane_matrix(v["$pl"])
        if "$obj" in v:
            return find(v["$obj"]["name"])
    if isinstance(v, list):
        return [from_json(x) for x in v]
    return v


def list_objects(a):
    t = (a.get("type") or "").strip().lower()
    lab = (a.get("label") or "").strip().lower()
    res = []
    for o in scene().objects:
        if t:
            kind = (o.get("nodus_kind") or "").lower()
            if not (fnmatch.fnmatch(o.type.lower(), t) or fnmatch.fnmatch(kind, t)):
                continue
        if lab and not fnmatch.fnmatch(o.name.lower(), lab):
            continue
        res.append(info(o))
    return res


def _mesh_volume(o):
    if o.type != "MESH":
        return None
    bm = bmesh.new()
    dg = bpy.context.evaluated_depsgraph_get()
    bm.from_object(o, dg)
    bm.transform(o.matrix_world)
    vol = bm.calc_volume(signed=False)
    area = sum(f.calc_area() for f in bm.faces)
    bm.free()
    return vol / (S ** 3), area / (S ** 2)


def object_details(a):
    bpy.context.view_layer.update()
    res = []
    for n in a["names"]:
        o = find(n)
        if o is None:
            res.append(None)
            continue
        r = info(o)
        r["placement"] = matrix_plane(o.matrix_world)
        pts = [o.matrix_world @ Vector(c) for c in o.bound_box]
        if pts:
            r["bbox"] = [min(p.x for p in pts) / S, min(p.y for p in pts) / S, min(p.z for p in pts) / S,
                         max(p.x for p in pts) / S, max(p.y for p in pts) / S, max(p.z for p in pts) / S]
        va = _mesh_volume(o)
        if va:
            r["volume"], r["area"] = va
        if o.get("parametrus_profile"):
            r["profile"] = o["parametrus_profile"]
        if o.data is not None and hasattr(o.data, "materials") and len(o.data.materials) and o.data.materials[0]:
            r["material"] = o.data.materials[0].name
        res.append(r)
    return res


_ALIAS = {"Label": "name", "Name": "name", "Placement": "matrix_world"}


def _resolve(o, path):
    """'location', 'data.vertices', 'parametrus_x' (custom property) ..."""
    path = _ALIAS.get(path, path)
    cur = o
    for part in path.split("."):
        if hasattr(cur, part):
            cur = getattr(cur, part)
        elif hasattr(cur, "keys") and part in cur.keys():
            cur = cur[part]
        else:
            raise AttributeError(part)
    return cur


def get_props(a):
    o = find(a["name"])
    if o is None:
        raise ValueError("Object '%s' not found" % a["name"])
    res = {}
    for p in a.get("props") or []:
        try:
            v = _resolve(o, p)
            if isinstance(v, Vector) and len(v) == 3:
                v = Vector(v)       # location etc. are positions in m -> mm
            res[p] = to_json(v)
        except AttributeError:
            res[p] = None
    return res


def set_prop(a):
    o = find(a["name"])
    if o is None:
        raise ValueError("Object '%s' not found" % a["name"])
    p = _ALIAS.get(a["prop"], a["prop"])
    v = from_json(a.get("value"))
    head, _, last = p.rpartition(".")
    target = _resolve(o, head) if head else o
    if p == "name":
        o.name = str(v)
    elif hasattr(target, last) and not last.startswith("parametrus_"):
        setattr(target, last, v)
    elif a.get("create") or (hasattr(target, "keys") and last in target.keys()):
        target[last] = v if not isinstance(v, Vector) else list(v)
    else:
        raise ValueError("Object '%s' has no property '%s'" % (o.name, p))
    return info(o)


OWNER = "parametrus_owner"
FREE = "free:"          # tag of a part no graph manages: "free:<node>" = released by that node, "free:" = made by an agent


def _owns(o, owner):
    """True when o belongs to the node `owner`: object names are reused (and a saved graph keeps the names of another
    session's scene), so a remembered name alone may point to an object of another node."""
    if not owner:
        return True
    if OWNER in o.keys():
        return o[OWNER] in (owner, FREE + owner)
    return COLLECTION in [c.name for c in o.users_collection]     # older bridge without owner tag: any Parametrus object


def _owned(fn):
    """Bake command with "owner": the remembered object ("name") is only reused when it belongs to that node."""
    def run(a):
        owner = a.get("owner")
        if owner and a.get("name"):
            o = find(a["name"])
            if o is not None and not _owns(o, owner):
                a = dict(a)
                a["name"] = None
        r = fn(a)
        if owner and isinstance(r, dict) and r.get("name"):
            o = find(r["name"])
            if o is not None and o.get(OWNER) != owner:
                o[OWNER] = owner
        return r
    return run


def delete(a):
    owner = a.get("owner")
    n = 0
    for name in a.get("names", []):
        o = find(name)
        if o is not None and _owns(o, owner):
            _remove(o)
            n += 1
    return n


def run_python(a):
    ns = {"bpy": bpy, "scene": scene(), "Vector": Vector, "Matrix": Matrix, "result": None, "SCALE": S}
    for k, v in (a.get("vars") or {}).items():
        ns[k] = from_json(v)
    exec(a["code"], ns)
    return to_json(ns.get("result"))


def selection(a):
    return [info(o) for o in scene().objects if o.select_get()]


def doc_info(a):
    return {"name": scene().name, "label": scene().name, "file": bpy.data.filepath, "objects": len(scene().objects)}


def recompute(a):
    bpy.context.view_layer.update()
    if a.get("fit") and not bpy.app.background:
        for win in bpy.context.window_manager.windows:
            for area in win.screen.areas:
                if area.type == "VIEW_3D":
                    with bpy.context.temp_override(window=win, area=area):
                        bpy.ops.view3d.view_all()
    return len(scene().objects)


def new_doc(a):
    """Empties the Parametrus collection (tests, fresh start); other objects are left alone."""
    for cname in (COLLECTION, RESULTS_COLLECTION):
        c = bpy.data.collections.get(cname)
        if c is not None:
            for o in list(c.objects):
                _remove(o)
    return doc_info(a)


def save_doc(a):
    f = a.get("file") or bpy.data.filepath
    if not f:
        raise ValueError("The file has never been saved: give a file name")
    bpy.ops.wm.save_as_mainfile(filepath=f)
    return doc_info(a)


RESULTS_COLLECTION = "Parametrus Results"


def _rgba(c):
    """'#RRGGBB' / '#AARRGGBB' text or 0xAARRGGBB number -> (r, g, b, a) 0..1 (sRGB values as typed)."""
    if isinstance(c, str):
        c = int(c.lstrip("#"), 16) | (0xFF000000 if len(c.lstrip("#")) <= 6 else 0)
    c = int(c)
    return (((c >> 16) & 255) / 255.0, ((c >> 8) & 255) / 255.0, (c & 255) / 255.0, ((c >> 24) & 255) / 255.0 or 1.0)


def show_lines(a):
    """Draws polylines as tubes in the collection "Parametrus Results", one object per colour (viewport colour = material
    colour). args: name (set of lines; the same name replaces the earlier one), polylines [[[x, y, z] mm, ...], ...],
    colors (one per polyline), width (tube diameter, mm), owner. Result: {"objects": n, "polylines": m}."""
    name = a.get("name") or "Lines"
    owner = a.get("owner") or name
    sc = scene()
    coll = bpy.data.collections.get(RESULTS_COLLECTION)
    if coll is None:
        coll = bpy.data.collections.new(RESULTS_COLLECTION)
    if coll.name not in sc.collection.children:
        sc.collection.children.link(coll)
    for o in list(coll.objects):
        if o.get(OWNER) == owner:
            _remove(o)
    lines = a.get("polylines") or []
    colors = a.get("colors") or []
    groups = {}
    for i, pl in enumerate(lines):
        c = colors[i] if i < len(colors) else "#808080"
        groups.setdefault(_rgba(c), []).append(pl)
    width = float(a.get("width") or 40.0) * S
    n = 0
    for rgba, pls in groups.items():
        cu = bpy.data.curves.new("%s %02X%02X%02X" % (name, *[int(round(v * 255)) for v in rgba[:3]]), "CURVE")
        cu.dimensions = "3D"
        cu.bevel_depth = width / 2
        cu.bevel_resolution = 2
        for pl in pls:
            if len(pl) < 2:
                continue
            sp = cu.splines.new("POLY")
            sp.points.add(len(pl) - 1)
            for k, pt in enumerate(pl):
                v = V(pt)
                sp.points[k].co = (v.x, v.y, v.z, 1.0)
        mat = bpy.data.materials.new(cu.name)
        mat.diffuse_color = rgba
        cu.materials.append(mat)
        o = bpy.data.objects.new(cu.name, cu)
        o.color = rgba
        o[OWNER] = owner
        coll.objects.link(o)
        n += 1
    return {"objects": n, "polylines": len(lines)}


def show_members(a):
    """Draws members with their real cross sections along a (deformed) centre line, in the collection "Parametrus Results".
    args: name, owner, wire (draw as wireframe, e.g. the undeformed state), members: [{profile, points [[x, y, z] mm along the axis],
    ey [3], ez [3] (global unit vectors of the section's width and height direction), color}].
    The section is swept with a frame that follows the tangent: y = ey made perpendicular to it, z = tangent x y.
    Result: {"objects": n, "members": m}."""
    name = a.get("name") or "Members"
    owner = a.get("owner") or name
    sc = scene()
    coll = bpy.data.collections.get(RESULTS_COLLECTION)
    if coll is None:
        coll = bpy.data.collections.new(RESULTS_COLLECTION)
    if coll.name not in sc.collection.children:
        sc.collection.children.link(coll)
    for o in list(coll.objects):
        if o.get(OWNER) == owner:
            _remove(o)
    n = 0
    members = a.get("members") or []
    for k, m in enumerate(members):
        pts = [Vector(p) for p in m["points"]]
        if len(pts) < 2:
            continue
        prof = profiles.section_name(m.get("profile", "HEA200"))
        outer, inner = profiles.section(prof)
        ey0 = D(m["ey"]).normalized()
        rings, irings = [], ([] if inner else None)
        for i, p in enumerate(pts):
            t = (pts[min(i + 1, len(pts) - 1)] - pts[max(i - 1, 0)]).normalized()
            y = ey0 - t * ey0.dot(t)
            y = y.normalized() if y.length > 1e-9 else ey0
            z = t.cross(y)
            rings.append([tuple(p + y * x + z * yy) for x, yy in outer])
            if inner:
                irings.append([tuple(p + y * x + z * yy) for x, yy in inner])
        me = rings_mesh("%s %d" % (name, k), rings, irings)
        o = bpy.data.objects.new("%s %s %d" % (name, prof, k), me)
        o[OWNER] = owner
        o["parametrus_profile"] = prof
        col = _rgba(m.get("color") or "#808080")
        mat = bpy.data.materials.new(o.name)
        mat.diffuse_color = col
        me.materials.append(mat)
        o.color = col
        if a.get("wire"):
            o.display_type = "WIRE"
        coll.objects.link(o)
        n += 1
    return {"objects": n, "members": len(members)}


def _results_collection():
    sc = scene()
    coll = bpy.data.collections.get(RESULTS_COLLECTION)
    if coll is None:
        coll = bpy.data.collections.new(RESULTS_COLLECTION)
    if coll.name not in sc.collection.children:
        sc.collection.children.link(coll)
    return coll


def _replace_owned(coll, owner):
    for o in list(coll.objects):
        if o.get(OWNER) == owner:
            _remove(o)


def _prism_ring(bm, centre, r, n=10):
    return [bm.verts.new((centre[0] + r * math.cos(2 * math.pi * i / n), centre[1] + r * math.sin(2 * math.pi * i / n), centre[2])) for i in range(n)]


def _arrow_mesh(name, length, shaft_r, head_len, head_r):
    """Arrow along +Z from the origin (m): shaft and cone head."""
    bm = bmesh.new()
    head_len = min(head_len, length * 0.5)
    a = _prism_ring(bm, (0, 0, 0), shaft_r)
    b = _prism_ring(bm, (0, 0, length - head_len), shaft_r)
    c = _prism_ring(bm, (0, 0, length - head_len), head_r)
    tip = bm.verts.new((0, 0, length))
    n = len(a)
    for i in range(n):
        j = (i + 1) % n
        bm.faces.new((a[i], a[j], b[j], b[i]))
        bm.faces.new((b[i], b[j], c[j], c[i]))
        bm.faces.new((c[i], c[j], tip))
    bm.faces.new(list(reversed(a)))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    return me


def _colored_object(name, me, owner, rgba, coll):
    o = bpy.data.objects.new(name, me)
    o[OWNER] = owner
    mat = bpy.data.materials.new(name)
    mat.diffuse_color = rgba
    me.materials.append(mat)
    o.color = rgba
    coll.objects.link(o)
    return o


def show_arrows(a):
    """Force arrows. args: name, owner, color, items: [{point [x, y, z] mm, vector [x, y, z] (any unit)}], scale (mm per unit of the
    vector; 0 = the longest arrow gets "length" mm), length (mm, default 1000), width (shaft diameter, mm), tip (true: the arrow ends at
    the point, e.g. loads and reactions that act on it; false: it starts at the point).
    Result: {"objects": n}."""
    name = a.get("name") or "Arrows"
    owner = a.get("owner") or name
    coll = _results_collection()
    _replace_owned(coll, owner)
    items = a.get("items") or []
    mags = [D(i["vector"]).length for i in items]
    top = max(mags) if mags else 0.0
    scale = float(a.get("scale") or 0.0)
    if scale <= 0:
        scale = float(a.get("length") or 1000.0) / top if top > 0 else 1.0
    rgba = _rgba(a.get("color") or "#D02020")
    width = float(a.get("width") or 40.0) * S
    n = 0
    for k, it in enumerate(items):
        v = D(it["vector"])
        if v.length < 1e-12:
            continue
        length = v.length * scale * S
        me = _arrow_mesh("%s %d" % (name, k), length, width / 2, min(width * 4, length * 0.4), width * 1.6)
        o = _colored_object("%s %d" % (name, k), me, owner, rgba, coll)
        d = v.normalized()
        p = V(it["point"])
        if a.get("tip", False):
            p = p - d * length
        o.matrix_world = Matrix.Translation(p) @ d.to_track_quat("Z", "Y").to_matrix().to_4x4()
        n += 1
    return {"objects": n}


def show_supports(a):
    """Support symbols under the support points: Fixed = box, Pinned = cone, Roller = sphere on a cone, others = small box.
    args: name, owner, color, size (mm), items: [{point [x, y, z] mm, type}]. Result: {"objects": n}."""
    name = a.get("name") or "Supports"
    owner = a.get("owner") or name
    coll = _results_collection()
    _replace_owned(coll, owner)
    size = float(a.get("size") or 300.0) * S
    rgba = _rgba(a.get("color") or "#2060C0")
    n = 0
    for k, it in enumerate(a.get("items") or []):
        p = V(it["point"])
        kind = (it.get("type") or "Pinned").lower()
        bm = bmesh.new()
        if kind == "fixed":
            bmesh.ops.create_cube(bm, size=size)
            bmesh.ops.translate(bm, verts=bm.verts, vec=(0, 0, -size / 2))
        elif kind == "roller":
            bmesh.ops.create_uvsphere(bm, u_segments=12, v_segments=8, radius=size * 0.35)
            bmesh.ops.translate(bm, verts=bm.verts, vec=(0, 0, -size * 0.35))
        elif kind == "pinned":
            bmesh.ops.create_cone(bm, cap_ends=True, segments=16, radius1=size * 0.5, radius2=0.0, depth=size)
            bmesh.ops.translate(bm, verts=bm.verts, vec=(0, 0, -size / 2))
        else:
            bmesh.ops.create_cube(bm, size=size * 0.6)
            bmesh.ops.translate(bm, verts=bm.verts, vec=(0, 0, -size * 0.3))
        me = bpy.data.meshes.new("%s %d" % (name, k))
        bm.to_mesh(me)
        bm.free()
        o = _colored_object("%s %s %d" % (name, kind, k), me, owner, rgba, coll)
        o.location = p
        n += 1
    return {"objects": n}


def show_diagrams(a):
    """Filled diagrams between a base line and a curve (e.g. internal forces along members) with value labels.
    args: name, owner, items: [{base [[x, y, z] mm, ...], curve [...] (same number of points), color}], labels: [{point [x, y, z] mm, text}],
    text_size (mm), width (outline diameter, mm). Result: {"objects": n, "labels": m}."""
    name = a.get("name") or "Diagrams"
    owner = a.get("owner") or name
    coll = _results_collection()
    _replace_owned(coll, owner)
    width = float(a.get("width") or 15.0) * S
    groups = {}
    for it in a.get("items") or []:
        groups.setdefault(_rgba(it.get("color") or "#808080"), []).append(it)
    n = 0
    for rgba, items in groups.items():
        hexname = "%02X%02X%02X" % tuple(int(round(v * 255)) for v in rgba[:3])
        bm = bmesh.new()
        cu = bpy.data.curves.new("%s outline %s" % (name, hexname), "CURVE")
        cu.dimensions = "3D"
        cu.bevel_depth = width / 2
        cu.bevel_resolution = 1
        for it in items:
            base = [V(p) for p in it["base"]]
            curve = [V(p) for p in it["curve"]]
            if len(base) != len(curve) or len(base) < 2:
                continue
            for i in range(len(base) - 1):
                ring = []
                for p in (base[i], base[i + 1], curve[i + 1], curve[i]):
                    if all((p - q).length > 1e-7 for q in ring):      # ordinates of zero length give triangles
                        ring.append(p)
                if len(ring) >= 3:
                    bm.faces.new([bm.verts.new(p) for p in ring])
            path = [base[0]] + curve + [base[-1]]
            sp = cu.splines.new("POLY")
            sp.points.add(len(path) - 1)
            for k, v in enumerate(path):
                sp.points[k].co = (v.x, v.y, v.z, 1.0)
        me = bpy.data.meshes.new("%s %s" % (name, hexname))
        bm.to_mesh(me)
        bm.free()
        _colored_object("%s %s" % (name, hexname), me, owner, rgba, coll)
        _colored_object("%s outline %s" % (name, hexname), cu, owner, rgba, coll)
        n += 2
    size = float(a.get("text_size") or 150.0) * S
    labels = a.get("labels") or []
    for k, lab in enumerate(labels):
        fc = bpy.data.curves.new("%s label %d" % (name, k), "FONT")
        fc.body = str(lab.get("text", ""))
        fc.size = size
        fc.align_x = "CENTER"
        o = _colored_object("%s label %d" % (name, k), fc, owner, _rgba("#101010"), coll)
        o.location = V(lab["point"])
        o.rotation_euler = (math.pi / 2, 0.0, 0.0)     # upright, readable from the front (-Y)
        o.show_in_front = True
    return {"objects": n, "labels": len(labels)}


def clear_lines(a):
    owner = a.get("owner") or a.get("name") or "Lines"
    coll = bpy.data.collections.get(RESULTS_COLLECTION)
    n = 0
    if coll is not None:
        for o in list(coll.objects):
            if o.get(OWNER) == owner:
                _remove(o)
                n += 1
    return n


BRIDGE = sys.modules[__name__]

COMMANDS = {
    "ping": lambda a: {"bridge": VERSION, "blender": bpy.app.version_string, "gui": not bpy.app.background, "doc": doc_info(a), "scale": S},
    "doc.info": doc_info,
    "doc.new": new_doc,
    "doc.empty": lambda a: empty_scene(),
    "doc.save": save_doc,
    "doc.recompute": recompute,
    "beam": _owned(lambda a: member(a, "Beam")),
    "column": _owned(lambda a: member(a, "Column")),
    "polybeam": _owned(polybeam),
    "plate": _owned(plate),
    "solid": _owned(solid),
    "boolean": _owned(boolean),
    "list": list_objects,
    "details": object_details,
    "props.get": get_props,
    "props.set": set_prop,
    "delete": delete,
    "exists": lambda a: [find(n) is not None for n in a.get("names", [])],
    "python": run_python,
    "selection": selection,
    "model.info": lambda a: model.info(BRIDGE, a),
    "model.list": lambda a: model.list_parts(BRIDGE, a),
    "model.get": lambda a: model.get_parts(BRIDGE, a),
    "model.select": lambda a: model.select(BRIDGE, a),
    "model.apply": lambda a: model.apply(BRIDGE, a),
    "model.release": lambda a: model.release(BRIDGE, a),
    "lines.show": show_lines,
    "lines.clear": clear_lines,
    "members.show": show_members,
    "arrows.show": show_arrows,
    "supports.show": show_supports,
    "diagrams.show": show_diagrams,
}


def handle(line):
    try:
        req = json.loads(line)
    except Exception as e:
        return {"id": None, "ok": False, "error": "Bad JSON: %s" % e}
    rid = req.get("id")
    try:
        fn = COMMANDS.get(req.get("cmd"))
        if fn is None:
            raise ValueError("Unknown command '%s'" % req.get("cmd"))
        return {"id": rid, "ok": True, "result": fn(req.get("args") or {})}
    except Exception as e:
        _log("Parametrus bridge: " + traceback.format_exc())
        return {"id": rid, "ok": False, "error": "%s: %s" % (type(e).__name__, e)}


def _log(text):
    path = (os.environ.get("PARAMETRUS_BRIDGE_LOG") or os.environ.get("NODUS_BRIDGE_LOG"))
    if path:
        with open(path, "a") as f:
            f.write(text + "\n")


# ---------------------------------------------------------------- server

class Server(object):
    def __init__(self, port=None, gui=None):
        self.port = port or default_port()
        self.gui = (not bpy.app.background) if gui is None else gui
        self.sock = None
        self.running = False
        self.jobs = queue.Queue()

    def start(self):
        self.sock = _bind(self.port)
        self.running = True
        if self.gui:
            threading.Thread(target=self._accept_loop, daemon=True).start()
            bpy.app.timers.register(self._pump, first_interval=0.02, persistent=True)
        print("Parametrus bridge %s listening on 127.0.0.1:%d" % (VERSION, self.port))

    def stop(self):
        self.running = False
        try:
            if bpy.app.timers.is_registered(self._pump):
                bpy.app.timers.unregister(self._pump)
        except Exception:
            pass
        try:
            self.sock.shutdown(socket.SHUT_RDWR)   # Linux: close() alone leaves a blocked accept() holding the port
        except Exception:
            pass
        try:
            self.sock.close()
        except Exception:
            pass
        print("Parametrus bridge stopped")

    def _accept_loop(self):
        while self.running:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                break
            threading.Thread(target=self._client, args=(conn, self._dispatch_main), daemon=True).start()

    def _dispatch_main(self, line):
        box, ev = {}, threading.Event()
        self.jobs.put((line, box, ev))
        ev.wait()
        return box["r"]

    def _pump(self):
        # Parametrus sends the next request right after each answer: wait a moment for it instead of returning to the
        # 20 ms timer (that latency per object made big graphs slow); give the UI a turn at least every 0.3 s.
        if not self.running:
            return None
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
        return 0.02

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
                f.write((json.dumps(dispatch(line)) + "\n").encode("utf-8"))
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
    global _server
    if _server is not None and _server.running:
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
