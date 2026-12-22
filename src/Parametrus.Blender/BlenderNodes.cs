// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Parametrus.Bridge;
using Parametrus.Core.Graph;

namespace Parametrus.Blender
{
    // Blender nodes: same logic as the FreeCAD nodes (Parametrus.Bridge/BridgeNodes.cs), only ids, names and descriptions differ.

    // Beam, Column, Poly Beam, Plate and the position pickers have the same ports and give the same part as the
    // Tekla nodes (Parametrus.Core.Hosting.HostNodes): a .prmtrs file from any host gives the same result here.

    [Node("blender.struct.beam", "Beam", "Blender", "Structure", Description = "Creates/updates a beam between two points (same inputs and placement as in every Parametrus host).", Keywords = "part steel profile member create")]
    public sealed class BlBeamNode : BridgeBeamNode<BlObject, BlenderBinding> { }

    [Node("blender.struct.beamfromline", "Beam From Line", "Blender", "Structure", Description = "Creates/updates a beam along a line, with bundled 'Part Attributes' and 'Position Settings'. Profile overrides the profile of the attributes.", Keywords = "part beam line curve attributes position create")]
    public sealed class BlBeamFromLineNode : BridgeBeamFromLineNode<BlObject, BlenderBinding> { }

    [Node("blender.part.attributes", "Part Attributes", "Blender", "Position", Description = "Bundles name, profile, material, finish, class, phase and user attributes into one value for 'Beam From Line'.", Keywords = "attributes properties bundle name profile material class phase uda")]
    public sealed class BlPartAttributesNode : BridgePartAttributesNode { }

    [Node("blender.part.positionsettings", "Position Settings", "Blender", "Position", Description = "Bundles position plane, rotation, depth and offsets into one value for 'Beam From Line'.", Keywords = "position plane rotation depth offset bundle")]
    public sealed class BlPositionSettingsNode : BridgePositionSettingsNode { }

    [Node("blender.struct.column", "Column", "Blender", "Structure", Description = "Creates/updates a column from a base point and height.", Keywords = "part steel post vertical create")]
    public sealed class BlColumnNode : BridgeColumnNode<BlObject, BlenderBinding> { }

    [Node("blender.struct.polybeam", "Poly Beam", "Blender", "Structure", Description = "Creates/updates a polybeam through points (mitred corners, optional arcs).", Keywords = "part bent polyline create")]
    public sealed class BlPolyBeamNode : BridgePolyBeamNode<BlObject, BlenderBinding> { }

    [Node("blender.struct.plate", "Contour Plate", "Blender", "Structure", Description = "Creates/updates a plate from a closed outline; thickness from the profile (PL20).", Keywords = "part plate sheet polygon slab create")]
    public sealed class BlPlateNode : BridgePlateNode<BlObject, BlenderBinding> { }

    [Node("blender.preset.plane", "Position Plane", "Blender", "Position", Description = "On plane position of a part: Left, Middle, Right. Connect to 'Position Plane'.", Keywords = "position plane left middle right on plane")]
    public sealed class BlPlanePreset : BridgePlanePreset { }

    [Node("blender.preset.rotation", "Rotation", "Blender", "Position", Description = "Rotation of a part: Front, Top, Back, Below. Connect to 'Rotation'.", Keywords = "position rotation front top back below")]
    public sealed class BlRotationPreset : BridgeRotationPreset { }

    [Node("blender.preset.depth", "Position Depth", "Blender", "Position", Description = "At depth position of a part: Middle, Front, Behind. Connect to 'Position Depth'.", Keywords = "position depth middle front behind at depth")]
    public sealed class BlDepthPreset : BridgeDepthPreset { }

    [Node("blender.preset.class", "Class", "Blender", "Position", Description = "Part class (colour of the part). Connect to 'Class'.", Keywords = "class color colour number")]
    public sealed class BlClassPreset : BridgeClassPreset { }

    [Node("blender.preset.position", "Part Position", "Blender", "Position", Description = "Plane, rotation and depth with offsets in one node. The outputs go to the matching inputs of Beam, Column, Poly Beam.", Keywords = "position plane rotation depth offset placement")]
    public sealed class BlPartPositionNode : BridgePartPositionNode { }

    [Node("blender.mesh.box", "Box", "Blender", "Mesh", Description = "Creates/updates a box mesh; the plane is its corner and orientation.", Keywords = "cuboid block cube primitive")]
    public sealed class BlBoxNode : BridgeBoxNode<BlObject, BlenderBinding> { }

    [Node("blender.mesh.cylinder", "Cylinder", "Blender", "Mesh", Description = "Creates/updates a cylinder mesh standing on the plane.", Keywords = "round rod tube primitive")]
    public sealed class BlCylinderNode : BridgeCylinderNode<BlObject, BlenderBinding> { }

    [Node("blender.mesh.sphere", "Sphere", "Blender", "Mesh", Description = "Creates/updates a UV sphere mesh.", Keywords = "ball primitive")]
    public sealed class BlSphereNode : BridgeSphereNode<BlObject, BlenderBinding> { }

    [Node("blender.mesh.extrude", "Extrude", "Blender", "Mesh", Description = "Creates/updates a mesh by extruding a closed planar outline along a vector.", Keywords = "extrusion prism solid")]
    public sealed class BlExtrudeNode : BridgeExtrudeNode<BlObject, BlenderBinding> { }

    [Node("blender.mesh.polyline", "Polyline", "Blender", "Mesh", Description = "Creates/updates a poly curve through points.", Keywords = "curve line path axis")]
    public sealed class BlPolylineNode : BridgePolylineNode<BlObject, BlenderBinding> { }

    [Node("blender.mesh.boolean", "Boolean", "Blender", "Mesh", Description = "Cut, fuse or intersect two meshes (exact solver). The result is a new mesh; A and B are hidden.", Keywords = "difference union intersection subtract cut hole")]
    public sealed class BlBooleanNode : BridgeBooleanNode<BlObject, BlenderBinding> { }

    [Node("blender.scene.info", "Scene", "Blender", "Scene", Description = "Connection state and the current Blender scene. Connect a Button to Refresh to re-read.", Keywords = "connection status file info version")]
    public sealed class BlSceneNode : BridgeDocumentNode<BlObject, BlenderBinding> { }

    [Node("blender.object.objects", "Objects", "Blender", "Query", Description = "Objects of the scene filtered by Blender type (MESH, CURVE, ...) or Parametrus kind (Beam, Plate, ...) and name (wildcards).", Keywords = "filter find list by type select query")]
    public sealed class BlObjectsNode : BridgeObjectsNode<BlObject, BlenderBinding> { }

    [Node("blender.object.selected", "Selected Objects", "Blender", "Query", Description = "Objects currently selected in Blender. Connect a Button to Refresh to re-read.", Keywords = "selection get pick current")]
    public sealed class BlSelectedNode : BridgeSelectedNode<BlObject, BlenderBinding> { }

    [Node("blender.object.info", "Object Info", "Blender", "Query", Description = "Name, type, placement, bounding box, volume, profile and material of Blender objects (mm).", Keywords = "properties placement bounding box volume")]
    public sealed class BlObjectInfoNode : BridgeObjectInfoNode<BlObject, BlenderBinding> { }

    [Node("blender.object.getprop", "Get Property", "Blender", "Query", Description = "Reads a property (Label/name, location, rotation_euler, data.name, ...) or custom property of Blender objects. Same ports as Tekla's Get User Attribute.", Keywords = "attribute read value custom property")]
    public sealed class BlGetPropertyNode : BridgeGetPropertyNode<BlObject, BlenderBinding> { }

    [Node("blender.object.setprop", "Set Property", "Blender", "Modify", Description = "Writes a property or custom property of Blender objects when Run is true. Missing custom properties are created. Same ports as Tekla's Set User Attribute.", Keywords = "attribute write value custom property")]
    public sealed class BlSetPropertyNode : BridgeSetPropertyNode<BlObject, BlenderBinding> { }

    [Node("blender.object.delete", "Delete Objects", "Blender", "Modify", Description = "Deletes the given Blender objects when Run is true (use a Button).", Keywords = "remove erase")]
    public sealed class BlDeleteNode : BridgeDeleteNode<BlObject, BlenderBinding> { }

    [Node("blender.script.python", "Blender Python", "Blender", "Script", Description = "Runs Python (bpy) code inside Blender. Inputs x and y are available as variables (also bpy, scene); assign the output to 'result'.", Keywords = "script code bpy exec evaluate")]
    public sealed class BlPythonNode : BridgePythonNode<BlObject, BlenderBinding> { }

    [Node("blender.scene.update", "Update", "Blender", "Scene", Description = "Updates the view layer; Fit also frames all objects in the 3D views.", Keywords = "recompute refresh fit view")]
    public sealed class BlUpdateNode : BridgeRecomputeNode<BlObject, BlenderBinding> { }

    [Node("blender.scene.save", "Save File", "Blender", "Scene", Description = "Saves the .blend file (to File, if given) when Run is true.", Keywords = "store write blend file")]
    public sealed class BlSaveNode : BridgeSaveNode<BlObject, BlenderBinding> { }
}

namespace Parametrus.Blender
{
    [Node("blender.view.lines", "Show Lines", "Blender", "Display", Description = "Shows polylines as coloured tubes in Blender (e.g. analysis results coloured by utilization, from any host program's model). One object per colour in the collection 'Parametrus Results'.", Keywords = "display result colour deformed lines tube overlay")]
    public sealed class BlLinesNode : BridgeLinesNode<BlObject, BlenderBinding> { }

    [Node("blender.view.members", "Show Members", "Blender", "Display", Description = "Shows members with their real cross sections along given centre lines in Blender, e.g. analysis members along their deformed shape (exaggerated deformation, true profile size), coloured per member. One object per member in the collection 'Parametrus Results'.", Keywords = "display result deformed profile sweep overlay members")]
    public sealed class BlMembersNode : BridgeMembersNode<BlObject, BlenderBinding> { }

    [Node("blender.view.arrows", "Show Arrows", "Blender", "Display", Description = "Shows force vectors as arrows in Blender (applied loads, support reactions); switch them on and off with Run. One object per arrow in the collection 'Parametrus Results'.", Keywords = "display forces loads reactions arrows vectors overlay")]
    public sealed class BlArrowsNode : BridgeArrowsNode<BlObject, BlenderBinding> { }

    [Node("blender.view.supports", "Show Supports", "Blender", "Display", Description = "Shows support symbols in Blender (Fixed = box, Pinned = cone, Roller = sphere); switch them on and off with Run.", Keywords = "display supports bearings lager overlay symbols")]
    public sealed class BlSupportsNode : BridgeSupportsNode<BlObject, BlenderBinding> { }

    [Node("blender.view.diagrams", "Show Diagrams", "Blender", "Display", Description = "Shows filled diagrams along lines in Blender, e.g. internal forces (N, V, T, M) along analysis members, with value labels; switch them on and off with Run.", Keywords = "display diagram moment shear normal force values labels overlay")]
    public sealed class BlDiagramsNode : BridgeDiagramsNode<BlObject, BlenderBinding> { }
}
