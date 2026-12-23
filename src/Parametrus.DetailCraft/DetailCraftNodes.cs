// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json.Nodes;
using Parametrus.Bridge;
using Parametrus.Core.Graph;

namespace Parametrus.DetailCraft
{
    // Same ports and placement as the Tekla nodes (Parametrus.Core.Hosting.HostNodes): a .prmtrs file from any host
    // gives the same members here. Class, colour, finish and part prefixes have no DetailCraft counterpart.

    internal static class Warnings
    {
        public static void Report(SolveAccess da, JsonNode answer)
        {
            if ((string)answer?["warning"] is string w && w.Length > 0) da.Warn(w);
        }
    }

    [Node("detailcraft.struct.beam", "Beam", "DetailCraft", "Structure", Description = "Creates/updates a beam between two points (same inputs and placement as in every Parametrus host).", Keywords = "part steel profile member create")]
    public sealed class DcBeamNode : BridgeBeamNode<DcMember, DetailCraftBinding>
    {
        protected override void Answered(SolveAccess da, JsonNode answer) => Warnings.Report(da, answer);
    }

    [Node("detailcraft.struct.beamfromline", "Beam From Line", "DetailCraft", "Structure", Description = "Creates/updates a beam along a line, with bundled 'Part Attributes' and 'Position Settings'.", Keywords = "part beam line curve attributes position create")]
    public sealed class DcBeamFromLineNode : BridgeBeamFromLineNode<DcMember, DetailCraftBinding>
    {
        protected override void Answered(SolveAccess da, JsonNode answer) => Warnings.Report(da, answer);
    }

    [Node("detailcraft.struct.column", "Column", "DetailCraft", "Structure", Description = "Creates/updates a column from a base point and height.", Keywords = "part steel post vertical create")]
    public sealed class DcColumnNode : BridgeColumnNode<DcMember, DetailCraftBinding>
    {
        protected override void Answered(SolveAccess da, JsonNode answer) => Warnings.Report(da, answer);
    }

    [Node("detailcraft.struct.polybeam", "Poly Beam", "DetailCraft", "Structure", Description = "Creates/updates one straight beam per segment of a polyline (DetailCraft has no poly beam: no mitres, no arcs).", Keywords = "part bent polyline create")]
    public sealed class DcPolyBeamNode : BridgePolyBeamNode<DcMember, DetailCraftBinding>
    {
        protected override void Answered(SolveAccess da, JsonNode answer) => Warnings.Report(da, answer);
    }

    [Node("detailcraft.struct.plate", "Contour Plate", "DetailCraft", "Structure", Description = "Creates/updates flat plates of any outline. Other than rectangles this needs DetailCraft's assistant switch \"Press buttons and take pictures of the window\"; without it right-angled outlines are split into rectangles.", Keywords = "part plate sheet outline create")]
    public sealed class DcPlateNode : BridgePlateNode<DcMember, DetailCraftBinding>
    {
        protected override void Answered(SolveAccess da, JsonNode answer) => Warnings.Report(da, answer);
    }

    [Node("detailcraft.part.attributes", "Part Attributes", "DetailCraft", "Position", Description = "Bundles name, profile, material, phase into one value for 'Beam From Line'.", Keywords = "attributes properties bundle name profile material phase")]
    public sealed class DcPartAttributesNode : BridgePartAttributesNode { }

    [Node("detailcraft.part.positionsettings", "Position Settings", "DetailCraft", "Position", Description = "Bundles position plane, rotation, depth and offsets into one value for 'Beam From Line'.", Keywords = "position plane rotation depth offset bundle")]
    public sealed class DcPositionSettingsNode : BridgePositionSettingsNode { }

    [Node("detailcraft.preset.plane", "Position Plane", "DetailCraft", "Position", Description = "On plane position of a part: Left, Middle, Right.", Keywords = "position plane left middle right on plane")]
    public sealed class DcPlanePreset : BridgePlanePreset { }

    [Node("detailcraft.preset.rotation", "Rotation", "DetailCraft", "Position", Description = "Rotation of a part: Front, Top, Back, Below.", Keywords = "position rotation front top back below")]
    public sealed class DcRotationPreset : BridgeRotationPreset { }

    [Node("detailcraft.preset.depth", "Position Depth", "DetailCraft", "Position", Description = "At depth position of a part: Middle, Front, Behind.", Keywords = "position depth middle front behind at depth")]
    public sealed class DcDepthPreset : BridgeDepthPreset { }

    [Node("detailcraft.preset.class", "Class", "DetailCraft", "Position", Description = "Part class (not used by DetailCraft).", Keywords = "class color colour number")]
    public sealed class DcClassPreset : BridgeClassPreset { }

    [Node("detailcraft.preset.position", "Part Position", "DetailCraft", "Position", Description = "Plane, rotation and depth with offsets in one node.", Keywords = "position plane rotation depth offset placement")]
    public sealed class DcPartPositionNode : BridgePartPositionNode { }
}
