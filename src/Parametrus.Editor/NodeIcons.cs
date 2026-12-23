// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Parametrus.Core.Graph;

namespace Parametrus.Editor
{
    /// <summary>
    /// Own vector icons (16×16 design grid) for every node. Entries:
    ///   "s:..." stroked path, "f:..." filled path, "sf:...|..." stroke + fill, "t:..." short text symbol.
    /// Unknown nodes fall back to the category symbol.
    /// </summary>
    internal static class NodeIcons
    {
        // ---- reusable shapes
        private const string Dot = "M8,6.5 A1.5,1.5 0 1 1 8,9.5 A1.5,1.5 0 1 1 8,6.5 Z";
        private const string ListLines = "M3,4 H13 M3,8 H13 M3,12 H13";
        private const string TreeShape = "M3,3 V13 M3,5 H8 M3,11 H8 M8,5 H13 M8,5 V8 H13 M8,11 H13";
        private const string Page = "M4,2 H10 L13,5 V14 H4 Z M10,2 V5 H13";

        private static readonly Dictionary<string, string> Map = new Dictionary<string, string>
        {
            // Params / inputs
            ["script.csharp"] = "t:C#",
            ["script.python"] = "t:Py",
            ["core.remote.sender"] = "s:M8,9 V15 M5.5,6.5 A3.5,3.5 0 0 1 10.5,6.5 M3,4 A7,7 0 0 1 13,4 M7,9 H9",
            ["core.remote.receiver"] = "s:M8,1 V7 M3,7 A5,5 0 0 0 13,7 Z M8,12 V15 M5,15 H11",
            ["core.component.input"] = "s:M1,8 H9 M6,5 L9,8 L6,11 M11,3 H14 V13 H11",
            ["core.component.output"] = "s:M5,3 H2 V13 H5 M7,8 H15 M12,5 L15,8 L12,11",
            ["core.input.button"] = "sf:M3,5 H13 V11 H3 Z|M6,8 L10,8",
            ["core.input.slider"] = "sf:M2,8 H14|M9,5.5 H11 V10.5 H9 Z",
            ["core.input.textbox"] = "s:M2,3 H14 V13 H2 Z M4,6 H12 M4,8.5 H12 M4,11 H9",
            ["core.input.toggle"] = "sf:M5,5 H11 A3,3 0 0 1 11,11 H5 A3,3 0 0 1 5,5 Z|M11,6 A2,2 0 1 1 11,10 A2,2 0 1 1 11,6 Z",
            ["core.input.valuepicker"] = "s:M2,4 H14 V12 H2 Z M10,4 V12 M11,7 L12,8.5 L13,7",
            ["core.param.boolean"] = "t:T/F",
            ["core.param.data"] = "s:M4,3 C2,3 3,8 2,8 C3,8 2,13 4,13 M12,3 C14,3 13,8 14,8 C13,8 14,13 12,13",
            ["core.param.integer"] = "t:123",
            ["core.param.interval"] = "s:M2,8 H14 M3,5 V11 M13,5 V11",
            ["core.param.number"] = "t:1.5",
            ["core.param.point"] = "sf:M8,2 V5 M8,11 V14 M2,8 H5 M11,8 H14|" + Dot,
            ["core.param.text"] = "t:Aa",
            ["core.param.vector"] = "s:M3,13 L13,3 M13,3 H8 M13,3 V8",

            // Math
            ["std.math.add"] = "t:+", ["std.math.subtract"] = "t:−", ["std.math.multiply"] = "t:×", ["std.math.divide"] = "t:÷",
            ["std.math.integerdivide"] = "t:⌊÷⌋", ["std.math.modulo"] = "t:%", ["std.math.power"] = "t:xⁿ", ["std.math.negate"] = "t:±",
            ["std.math.abs"] = "t:|x|", ["std.math.sqrt"] = "t:√", ["std.math.sin"] = "t:sin", ["std.math.cos"] = "t:cos", ["std.math.tan"] = "t:tan",
            ["std.math.todegrees"] = "t:°", ["std.math.toradians"] = "t:rad", ["std.math.round"] = "t:≈", ["std.math.constant"] = "t:π",
            ["std.math.minimum"] = "s:M3,13 H13 M8,3 V10 M5,7 L8,10 L11,7", ["std.math.maximum"] = "s:M3,3 H13 M8,13 V6 M5,9 L8,6 L11,9", ["std.math.formula"] = "t:f(x)", ["std.math.statistics"] = "t:Σ",
            ["std.math.clamp"] = "s:M3,3 V13 M13,3 V13 M3,8 H13 M6,6 L3,8 L6,10 M10,6 L13,8 L10,10",
            ["std.math.mapvalue"] = "s:M2,4 H8 M2,12 H14 M5,4 L9,12 M7,10 L9,12 L10,9.5",
            ["std.math.domain"] = "s:M2,8 H14 M3,5 V11 M13,5 V11",
            ["std.math.domainbounds"] = "s:M2,8 H14 M3,5 V11 M13,5 V11 M3,13 H6 M10,13 H13",
            ["std.math.dividedomain"] = "s:M2,8 H14 M2,5 V11 M6,6 V10 M10,6 V10 M14,5 V11",
            ["std.math.sequence"] = "f:M2,10 H4 V12 H2 Z M6,8 H8 V12 H6 Z M10,6 H12 V12 H10 Z M14,4 H15.5 V12 H14 Z",
            ["std.math.cumulative"] = "s:M2,13 L5,11 L8,8 L11,6 L14,3 M2,13 H14",
            ["std.math.random"] = "f:M3,3 H5 V5 H3 Z M10,4 H12 V6 H10 Z M6,9 H8 V11 H6 Z M12,11 H14 V13 H12 Z M2,12 H4 V14 H2 Z",

            // Logic
            ["std.logic.and"] = "t:&", ["std.logic.or"] = "t:||", ["std.logic.xor"] = "s:M13.5,8 A5.5,5.5 0 1 1 2.5,8 A5.5,5.5 0 1 1 13.5,8 Z M4.1,4.1 L11.9,11.9 M11.9,4.1 L4.1,11.9", ["std.logic.not"] = "t:!",
            ["std.logic.compare"] = "t:<>", ["std.logic.ifelse"] = "s:M8,2 V6 M8,6 L3,12 M8,6 L13,12 M2,12 H4 M12,12 H14",
            ["std.logic.isvalid"] = "s:M3,8 L6.5,11.5 L13,4",

            // Lists
            ["std.list.count"] = "t:#",
            ["std.list.getitem"] = "sf:" + ListLines + "|M2,6.5 H14 V9.5 H2 Z",
            ["std.list.firstlast"] = "sf:" + ListLines + "|M2,2.5 H14 V5.5 H2 Z M2,10.5 H14 V13.5 H2 Z",
            ["std.list.indexof"] = "s:" + ListLines + " M14,8 L11,6 M14,8 L11,10",
            ["std.list.slice"] = "s:M3,4 H13 M3,12 H13 M2,7 H14 M2,9 H14 M2,7 V9 M14,7 V9",
            ["std.list.reverseorder"] = "s:M5,3 V13 M5,13 L3,11 M5,13 L7,11 M11,13 V3 M11,3 L9,5 M11,3 L13,5",
            ["std.list.sortitems"] = "s:M3,4 H6 M3,8 H9 M3,12 H13 M12,3 V9 M12,9 L10,7 M12,9 L14,7",
            ["std.list.rotate"] = "s:" + ListLines + " M1.5,12 C0,8 0,6 2,4",
            ["std.list.splitat"] = "s:M3,3 H13 M3,6 H13 M3,10 H13 M3,13 H13 M1,8 H15",
            ["std.list.splitmask"] = "s:M2,8 H6 M6,8 L10,4 H14 M6,8 L10,12 H14",
            ["std.list.insertat"] = "s:M3,4 H13 M3,12 H13 M8,6 V10 M6,8 H10",
            ["std.list.replaceat"] = "s:M3,4 H13 M3,12 H13 M4,8 H12 M10,6 L12,8 L10,10",
            ["std.list.removeat"] = "s:M3,4 H13 M3,12 H13 M6,6 L10,10 M10,6 L6,10",
            ["std.list.removenulls"] = "s:" + ListLines + " M10,6.5 L13,9.5",
            ["std.list.filter"] = "s:M2,3 H14 L9,9 V14 L7,13 V9 Z",
            ["std.list.repeateach"] = "s:M3,4 H7 M3,6 H7 M9,10 H13 M9,12 H13 M3,4 V6 M9,10 V12",
            ["std.list.repeatto"] = "s:M2,5 H6 M7,5 H11 M12,5 H14 M2,11 H6 M7,11 H11",
            ["std.list.chunk"] = "s:M2,4 H6 M2,7 H6 M10,4 H14 M10,7 H14 M2,11 H6 M10,11 H14",
            ["std.list.combinations"] = "s:M3,4 L13,12 M3,4 L13,4 M3,4 L13,8 M3,12 L13,4 M3,12 L13,12",
            ["std.list.interleave"] = "s:M2,4 C6,4 10,12 14,12 M2,12 C6,12 10,4 14,4",
            ["std.list.pairs"] = "s:M2,10 L5,6 L8,10 L11,6 L14,10",
            ["std.list.align"] = "s:M3,5 H13 M3,11 H9 M10,11 H13",

            // Sets
            ["std.set.union"] = "t:∪", ["std.set.intersection"] = "t:∩", ["std.set.difference"] = "t:∖", ["std.set.symdifference"] = "t:△",
            ["std.set.contains"] = "t:∋", ["std.set.subset"] = "t:⊆", ["std.set.distinct"] = "t:{1}",
            ["std.set.groupby"] = "s:M2,3 H6 V7 H2 Z M10,3 H14 V7 H10 Z M2,9 H6 V13 H2 Z M10,9 H14 V13 H10 Z",

            // Trees
            ["std.tree.structure"] = "s:" + TreeShape,
            ["std.tree.collapse"] = "s:M2,3 L8,8 M2,13 L8,8 M2,8 H14",
            ["std.tree.separate"] = "s:M2,8 H6 M6,8 L14,3 M6,8 H14 M6,8 L14,13",
            ["std.tree.combine"] = "s:M2,4 C8,4 8,8 14,8 M2,12 C8,12 8,8 14,8",
            ["std.tree.inputbranches"] = "s:M2,4 H8 M2,8 H8 M2,12 H8 M8,4 L14,6 M8,8 L14,8 M8,12 L14,10",
            ["std.tree.stripprefix"] = "s:M2,5 H5 M7,5 H14 M2,11 H5 M7,11 H14 M3,3 L4,7",
            ["std.tree.droplast"] = "s:M2,8 H9 M11,5 L14,11 M14,5 L11,11",
            ["std.tree.droplevels"] = "s:M2,5 H14 M2,11 H14 M2,8 L5,8 M4,6 L2,8 L4,10",
            ["std.tree.renumber"] = "t:0‥n",
            ["std.tree.removeempty"] = "s:" + TreeShape + " M11,11 L14,14",
            ["std.tree.transpose"] = "s:M3,3 H13 V13 M3,3 V13 H13 M3,3 L13,13",
            ["std.tree.getbranch"] = "sf:" + TreeShape + "|M8,3.5 H14 V6.5 H8 Z",
            ["std.tree.itemat"] = "f:" + Dot + " M3,2 H5 V14 H3 Z",
            ["std.tree.filterpaths"] = "s:M2,3 H14 L9,9 V14 L7,13 V9 Z M11,12 H15",
            ["std.tree.filtersize"] = "s:M2,3 H14 L9,9 V14 L7,13 V9 Z M12,10 V14",
            ["std.tree.mappaths"] = "s:M2,4 H6 M2,12 H6 M10,4 H14 M10,12 H14 M6,4 L10,12 M6,12 L10,4",
            ["std.tree.reshape"] = "s:M2,3 V13 M2,5 H6 M2,11 H6 M9,8 H14 M12,6 L14,8 L12,10",
            ["std.tree.makepath"] = "t:{;}",
            ["std.tree.pathindices"] = "t:{0}",

            // Text
            ["std.text.combine"] = "t:A+B", ["std.text.join"] = "t:a,b", ["std.text.split"] = "t:a|b", ["std.text.replace"] = "t:a→b",
            ["std.text.case"] = "t:Aa", ["std.text.info"] = "t:abc#", ["std.text.substring"] = "t:[ab]", ["std.text.format"] = "t:{0}",
            ["std.text.fromnumber"] = "t:1→A", ["std.text.tonumber"] = "t:A→1", ["std.text.regex"] = "t:.*",

            // Geometry
            ["std.struct.stairtower"] = "s:M2,14 H5 V11 H8 V8 H11 V5 H14 V2 M2,2 V14",
            ["std.struct.stairtowerframe"] = "s:M3,14 V2 M13,14 V2 M3,5 H13 M3,10 H13 M4,10 L12,5",
            ["std.geo.pointxyz"] = "sf:M2,14 L2,2 M2,14 L14,14|" + Dot,
            ["std.geo.pointcoords"] = "sf:M8,8 V14 M8,8 H2|" + Dot,
            ["std.geo.vectorxyz"] = "s:M3,13 L13,3 M13,3 H8 M13,3 V8",
            ["std.geo.vectorbetween"] = "sf:M4,12 L12,4 M12,4 H8 M12,4 V8|M2.5,12 A1.5,1.5 0 1 1 5.5,12 A1.5,1.5 0 1 1 2.5,12 Z",
            ["std.geo.vectorops"] = "s:M3,13 L13,13 M3,13 L3,3 M3,13 L11,5",
            ["std.geo.scalevector"] = "s:M2,12 L8,6 M8,6 L14,0.5 M8,6 H5 M8,6 V9",
            ["std.geo.distance"] = "s:M3,8 H13 M3,5 V11 M13,5 V11",
            ["std.geo.line"] = "sf:M3,13 L13,3|M1.5,13 A1.5,1.5 0 1 1 4.5,13 A1.5,1.5 0 1 1 1.5,13 Z M11.5,3 A1.5,1.5 0 1 1 14.5,3 A1.5,1.5 0 1 1 11.5,3 Z",
            ["std.geo.linedir"] = "sf:M3,13 L13,3 M13,3 H9 M13,3 V7|M1.5,13 A1.5,1.5 0 1 1 4.5,13 A1.5,1.5 0 1 1 1.5,13 Z",
            ["std.geo.lineprops"] = "sf:M3,13 L13,3|M6.5,8 A1.5,1.5 0 1 1 9.5,8 A1.5,1.5 0 1 1 6.5,8 Z",
            ["std.geo.lineline"] = "sf:M2,3 L14,13 M2,13 L14,3|" + Dot,
            ["std.geo.closestpoint"] = "sf:M2,12 L14,12 M8,3 V12|M6.5,3 A1.5,1.5 0 1 1 9.5,3 A1.5,1.5 0 1 1 6.5,3 Z",
            ["std.geo.pointonline"] = "sf:M2,12 L14,4|M8.5,8 A1.5,1.5 0 1 1 11.5,8 A1.5,1.5 0 1 1 8.5,8 Z",
            ["std.geo.dividecount"] = "s:M2,8 H14 M2,5 V11 M6,6 V10 M10,6 V10 M14,5 V11",
            ["std.geo.divideLength"] = "s:M2,8 H14 M2,5 V11 M7,6 V10 M12,6 V10 M2,13 H7",
            ["std.geo.polyline"] = "s:M2,13 L6,5 L10,11 L14,3",
            ["std.geo.polylineparts"] = "s:M2,13 L5,7 M7,6 L9,10 M11,11 L14,4",
            ["std.geo.planeaxes"] = "s:M2,12 L6,5 H14 L10,12 Z M8,9 L12,3",
            ["std.geo.planeprops"] = "s:M2,12 L6,5 H14 L10,12 Z M8,9 H13 M8,9 V14",
            ["std.geo.planepoint"] = "sf:M2,12 L6,5 H14 L10,12 Z|" + Dot,
            ["std.geo.worldplane"] = "s:M3,13 H14 M3,13 V2 M3,13 L0.5,15.5",
            ["std.geo.move"] = "s:M8,2 V14 M2,8 H14 M8,2 L6,4 M8,2 L10,4 M14,8 L12,6 M14,8 L12,10 M8,14 L6,12 M8,14 L10,12 M2,8 L4,6 M2,8 L4,10",
            ["std.geo.rotate"] = "s:M13,8 A5,5 0 1 1 8,3 M8,3 L10.5,1 M8,3 L10.5,5",
            ["std.geo.grid"] = "f:M2,2 H4 V4 H2 Z M7,2 H9 V4 H7 Z M12,2 H14 V4 H12 Z M2,7 H4 V9 H2 Z M7,7 H9 V9 H7 Z M12,7 H14 V9 H12 Z M2,12 H4 V14 H2 Z M7,12 H9 V14 H7 Z M12,12 H14 V14 H12 Z",
            ["std.geo.bounds"] = "sf:M2,2 H14 V14 H2 Z|" + Dot,
            ["std.geo.sortalong"] = "sf:M2,13 L14,3|M3,10.5 A1,1 0 1 1 5,10.5 A1,1 0 1 1 3,10.5 Z M7,7.5 A1,1 0 1 1 9,7.5 A1,1 0 1 1 7,7.5 Z M11,4.5 A1,1 0 1 1 13,4.5 A1,1 0 1 1 11,4.5 Z",
            ["std.geo.uniquepoints"] = "sf:M9,4 L13,8|M3,6.5 A1.5,1.5 0 1 1 6,6.5 A1.5,1.5 0 1 1 3,6.5 Z M10,10.5 A1.5,1.5 0 1 1 13,10.5 A1.5,1.5 0 1 1 10,10.5 Z",

            // Tekla model
            ["tekla.model.beam"] = "sf:M1,5 H15 M1,11 H15 M1,5 V11 M15,5 V11|M1,7.5 H15 V8.5 H1 Z",
            ["tekla.model.column"] = "sf:M5,1 V15 M11,1 V15 M5,1 H11 M5,15 H11|M7.5,1 H8.5 V15 H7.5 Z",
            ["tekla.model.polybeam"] = "s:M1,12 L6,5 H15 M1,15 L6,8 H15",
            ["tekla.model.contourplate"] = "sf:M2,12 L4,3 H12 L14,9 L9,14 Z|M2,12 L4,3 H12 L14,9 L9,14 Z",
            ["tekla.model.bolts"] = "sf:M2,6 H14 V10 H2 Z|M4,6.5 H6 V9.5 H4 Z M7,6.5 H9 V9.5 H7 Z M10,6.5 H12 V9.5 H10 Z",
            ["tekla.model.weld"] = "s:M2,12 H14 M2,12 V4 M3,10 L5,7 L7,10 L9,7 L11,10",
            ["tekla.model.component"] = "s:M8,2 L13,5 V11 L8,14 L3,11 V5 Z M8,8 L13,5 M8,8 L3,5 M8,8 V14",
            ["tekla.model.connection"] = "s:M1,9 H8 V14 M8,9 H15 M8,9 V2 M5,6 H11 V12 H5 Z",
            ["tekla.model.fitting"] = "s:M1,5 H11 M1,11 H11 M11,2 V14",
            ["tekla.model.cutplane"] = "s:M1,5 H15 M1,11 H15 M9,2 L13,14",
            ["tekla.model.partcut"] = "s:M1,4 H15 V12 H1 Z M6,6 H10 V10 H6 Z",
            ["tekla.model.grid"] = "s:M4,2 V14 M8,2 V14 M12,2 V14 M2,5 H14 M2,11 H14",
            ["tekla.model.gridinfo"] = "s:M4,2 V14 M10,2 V14 M2,5 H14 M2,11 H14 M10,12 L14,14",
            ["tekla.model.info"] = "s:M8,1.5 A6.5,6.5 0 1 1 7.99,1.5 M8,7 V12 M8,4.5 V5",
            ["tekla.model.objectsbytype"] = "s:M2,3 H14 L9,9 V14 L7,13 V9 Z",
            ["tekla.model.selected"] = "s:M2,2 H14 V14 H2 Z M5,8 L7,10 L11,5",
            ["tekla.model.pick"] = "s:M3,2 L3,13 L6,10 L8,14 L10,13 L8,9 L12,9 Z",
            ["tekla.model.pickpoint"] = "sf:M8,1 V5 M8,11 V15 M1,8 H5 M11,8 H15|" + Dot,
            ["tekla.model.byguid"] = "t:ID",
            ["tekla.model.highlight"] = "s:M1,8 C4,3 12,3 15,8 C12,13 4,13 1,8 Z M8,6 A2,2 0 1 1 7.99,6",
            ["tekla.model.deconstructpart"] = "s:M1,5 H15 V11 H1 Z M4,8 H12 M1,14 H5 M6,14 H10 M11,14 H15",
            ["tekla.model.reportproperty"] = "s:M3,2 H13 V14 H3 Z M5,5 H11 M5,8 H11 M5,11 H9",
            ["tekla.model.getuda"] = "t:@?",
            ["tekla.model.setuda"] = "t:@=",
            ["tekla.model.modifypart"] = "s:M2,14 L3,10 L11,2 L14,5 L6,13 Z M9,4 L12,7",
            ["tekla.model.delete"] = "s:M3,4 H13 M6,4 V2 H10 V4 M4,4 L5,14 H11 L12,4 M7,7 V11 M9,7 V11",
            ["tekla.model.assembly"] = "s:M2,2 H9 V9 H2 Z M7,7 H14 V14 H7 Z",
            ["tekla.model.addtoassembly"] = "s:M2,2 H9 V9 H2 Z M11,9 V15 M8,12 H14",
            ["tekla.preset.plane"] = "s:M2,3 V13 M8,3 V13 M14,3 V13 M5,8 H11",
            ["tekla.preset.rotation"] = "s:M8,2 A6,6 0 1 1 2,8 M2,8 L1,5 M2,8 L5,7",
            ["tekla.preset.depth"] = "s:M3,5 H11 V13 H3 Z M3,5 L6,2 H14 L11,5 M14,2 V10 L11,13",
            ["tekla.preset.class"] = "sf:M2,2 H14 V14 H2 Z|M4,4 H8 V8 H4 Z M8,8 H12 V12 H8 Z",
            ["tekla.preset.weldtype"] = "s:M2,13 H14 M2,13 L8,5 L14,13 M5,9 H11",
            ["tekla.preset.bolttype"] = "s:M5,2 H11 V5 H5 Z M8,5 V14 M6,11 H10",
            ["tekla.preset.position"] = "s:M2,8 H14 M8,2 V14 M4,4 L12,12 M5,8 A3,3 0 0 1 8,5",
            ["tekla.model.workplane"] = "s:M1,12 L5,6 H15 L11,12 Z M8,9 V2 M8,2 L6,4 M8,2 L10,4",

            // Tekla drawing
            ["tekla.drawing.list"] = "s:" + Page + " M6,8 H11 M6,10.5 H11",
            ["tekla.drawing.active"] = "sf:" + Page + "|M6,8 L9,10.5 L6,13 Z",
            ["tekla.drawing.create"] = "s:" + Page + " M8.5,7 V13 M5.5,10 H11.5",
            ["tekla.drawing.open"] = "s:" + Page + " M6,10 H11 M9,8 L11,10 L9,12",
            ["tekla.drawing.close"] = "s:" + Page + " M6,8 L11,13 M11,8 L6,13",
            ["tekla.drawing.deconstruct"] = "s:" + Page + " M6,8 H8 M6,10.5 H8 M10,8 H11 M10,10.5 H11",
            ["tekla.drawing.createview"] = "s:M2,3 H14 V13 H2 Z M5,6 H11 V10 H5 Z",
            ["tekla.drawing.deconstructview"] = "s:M2,3 H14 V13 H2 Z M5,6 H8 M5,8.5 H11 M5,11 H9",
            ["tekla.drawing.modifyview"] = "s:M2,3 H11 M2,3 V13 H14 V8 M8,10 L9,7 L14,2 L15,3 L10,8 Z",
            ["tekla.drawing.objectsinview"] = "sf:M2,3 H14 V13 H2 Z|M5,7 H8 V10 H5 Z M9.5,8 H11.5 V10 H9.5 Z",
            ["tekla.drawing.dimension"] = "s:M2,4 V12 M14,4 V12 M2,8 H14 M2,8 L4,6.5 M2,8 L4,9.5 M14,8 L12,6.5 M14,8 L12,9.5",
            ["tekla.drawing.mark"] = "s:M2,4 H11 L14,8 L11,12 H2 Z M5,8 H9",
            ["tekla.drawing.text"] = "t:A",
            // nodes added for importing larger definitions
            ["core.import.placeholder"] = "s:M3,3 H13 V13 H3 Z M6,6 Q8,4 10,6 Q10,8 8,9 V10 M8,12 V12.5",
            ["std.flow.pickpattern"] = "s:M2,4 H14 M2,8 H14 M2,12 H14 M5,2 V6 M11,6 V10 M5,10 V14",
            ["std.flow.pickstream"] = "s:M2,4 H7 L13,8 M2,12 H7 M13,8 H15",
            ["std.flow.routestream"] = "s:M1,8 H7 L13,4 H15 M7,8 L13,12 H15",
            ["std.geo.curveintersect"] = "sf:M2,12 Q8,0 14,12 M2,4 L14,10|" + Dot,
            ["std.geo.dividedistances"] = "s:M2,8 H14 M2,5 V11 M5,6 V10 M10,6 V10 M14,5 V11",
            ["std.geo.uniquecurves"] = "s:M2,5 L14,5 M2,8 L14,8 M2,12 L14,12 M9,10 L5,14",
            ["std.geo.splitatparams"] = "s:M2,8 H6 M8,8 H10 M12,8 H14 M7,4 V12 M11,4 V12",
            ["std.geo.extendline"] = "s:M5,11 L11,5 M2,14 L4,12 M12,4 L14,2",
            ["std.geo.flipline"] = "s:M3,5 H13 M13,5 L10,3 M3,11 H13 M3,11 L6,9",
            ["std.list.groupbysum"] = "s:M2,4 H6 M2,7 H6 M10,4 H14 M10,7 H14 M10,10 H14 M2,13 H14",
            ["std.list.removeconsecutive"] = "t:aa→a",
            ["std.list.replacenulls"] = "t:∅→x",
            ["std.list.replacevalues"] = "t:x→y",
            ["std.list.sift"] = "s:M2,3 H14 L9,9 V14 H7 V9 Z",
            ["std.list.deinterleave"] = "s:M2,8 H6 M6,8 L10,4 H14 M6,8 L10,12 H14",
            ["std.logic.nullcheck"] = "t:∅?",
            ["std.math.differences"] = "t:Δ",
            ["std.math.rounddecimals"] = "t:0.0",
            ["std.math.total"] = "t:Σ",
            ["std.text.matches"] = "t:a*",
            ["std.tree.branchesbyinput"] = "s:M2,3 H6 M2,8 H6 M2,13 H6 M6,3 L14,8 M6,8 H14 M6,13 L14,8",
            ["std.tree.branchoutputs"] = "s:M2,8 H6 M6,8 L14,3 M6,8 H14 M6,8 L14,13",
            ["std.tree.replacepaths"] = "t:{→}",
            ["std.tree.swaplast"] = "s:M3,5 H13 M13,5 L11,3 M13,11 H3 M3,11 L5,13",
            ["tekla.model.beamfromline"] = "s:M2,12 L14,4 M2,10 L12,3 M4,13 L14,6",
            ["blender.struct.beamfromline"] = "s:M2,12 L14,4 M2,10 L12,3 M4,13 L14,6",
            ["freecad.bim.beamfromline"] = "s:M2,12 L14,4 M2,10 L12,3 M4,13 L14,6",
            ["tekla.part.attributes"] = "s:M3,3 H13 V13 H3 Z M5,6 H11 M5,9 H11 M5,12 H9",
            ["blender.part.attributes"] = "s:M3,3 H13 V13 H3 Z M5,6 H11 M5,9 H11 M5,12 H9",
            ["freecad.part.attributes"] = "s:M3,3 H13 V13 H3 Z M5,6 H11 M5,9 H11 M5,12 H9",
            ["tekla.part.positionsettings"] = "s:M8,2 V14 M2,8 H14 M5,5 L11,11",
            ["blender.part.positionsettings"] = "s:M8,2 V14 M2,8 H14 M5,5 L11,11",
            ["freecad.part.positionsettings"] = "s:M8,2 V14 M2,8 H14 M5,5 L11,11",
            // FreeCAD (Parametrus)
            ["freecad.bim.beam"] = "sf:M1,5 H15 M1,11 H15 M1,5 V11 M15,5 V11|M1,7.5 H15 V8.5 H1 Z",
            ["freecad.bim.column"] = "sf:M5,1 V15 M11,1 V15 M5,1 H11 M5,15 H11|M7.5,1 H8.5 V15 H7.5 Z",
            ["freecad.bim.plate"] = "sf:M2,12 L4,3 H12 L14,9 L9,14 Z|M2,12 L4,3 H12 L14,9 L9,14 Z",
            ["freecad.aet.bolts"] = "sf:M5,2 H11 V5 H5 Z|M7,5 V14 H9 V5 M5,2 H11 V5 H5 Z M7,5 V14 H9 V5 M4,11 H12",
            ["tekla.model.facebolts"] = "sf:M5,2 H11 V5 H5 Z M7,5 V13 H9 V5 M3,15 H13|M5,2 H11 V5 H5 Z",
            ["freecad.part.box"] = "s:M2,5 L8,2 L14,5 V11 L8,14 L2,11 Z M2,5 L8,8 L14,5 M8,8 V14",
            ["freecad.part.cylinder"] = "s:M3,4 A5,2 0 1 0 13,4 A5,2 0 1 0 3,4 M3,4 V12 A5,2 0 0 0 13,12 V4",
            ["freecad.part.sphere"] = "s:M8,2 A6,6 0 1 1 7.99,2 M2,8 A6,2 0 0 0 14,8",
            ["freecad.part.extrude"] = "s:M2,10 H9 V14 H2 Z M2,10 L7,5 H14 L9,10 M14,5 V9 L9,14",
            ["freecad.part.polyline"] = "s:M1,12 L5,4 L10,10 L15,3",
            ["freecad.part.boolean"] = "s:M2,4 H10 V12 H2 Z M6,7 H14 V15 H6 Z",
            ["freecad.model.cutplane"] = "s:M1,5 H15 M1,11 H15 M9,2 L13,14",
            ["freecad.model.objects"] = "s:M2,3 H14 L9,9 V14 L7,13 V9 Z",
            ["freecad.model.selected"] = "s:M2,2 H14 V14 H2 Z M5,8 L7,10 L11,5",
            ["freecad.model.info"] = "s:M8,1.5 A6.5,6.5 0 1 1 7.99,1.5 M8,7 V12 M8,4.5 V5",
            ["freecad.model.getprop"] = "t:@?",
            ["freecad.model.setprop"] = "t:@=",
            ["freecad.model.delete"] = "s:M3,4 H13 M6,4 V2 H10 V4 M4,4 L5,14 H11 L12,4 M7,7 V11 M9,7 V11",
            ["freecad.model.python"] = "t:py",
            ["freecad.doc.info"] = "s:" + Page,
            ["freecad.doc.recompute"] = "s:M13,8 A5,5 0 1 1 8,3 M8,3 L10.5,1 M8,3 L10.5,5",
            ["freecad.doc.save"] = "s:M2,2 H12 L14,4 V14 H2 Z M5,2 V6 H11 V2 M5,14 V10 H11 V14",
            // Blender (Parametrus)
            ["blender.struct.beam"] = "sf:M1,5 H15 M1,11 H15 M1,5 V11 M15,5 V11|M1,7.5 H15 V8.5 H1 Z",
            ["blender.struct.column"] = "sf:M5,1 V15 M11,1 V15 M5,1 H11 M5,15 H11|M7.5,1 H8.5 V15 H7.5 Z",
            ["blender.struct.plate"] = "sf:M2,12 L4,3 H12 L14,9 L9,14 Z|M2,12 L4,3 H12 L14,9 L9,14 Z",
            ["freecad.bim.polybeam"] = "s:M1,12 L6,5 H15 M1,15 L6,8 H15",
            ["freecad.preset.plane"] = "s:M2,3 V13 M8,3 V13 M14,3 V13 M5,8 H11",
            ["freecad.preset.rotation"] = "s:M8,2 A6,6 0 1 1 2,8 M2,8 L1,5 M2,8 L5,7",
            ["freecad.preset.depth"] = "s:M3,5 H11 V13 H3 Z M3,5 L6,2 H14 L11,5 M14,2 V10 L11,13",
            ["freecad.preset.class"] = "sf:M2,2 H14 V14 H2 Z|M4,4 H8 V8 H4 Z M8,8 H12 V12 H8 Z",
            ["freecad.preset.position"] = "s:M2,8 H14 M8,2 V14 M4,4 L12,12 M5,8 A3,3 0 0 1 8,5",
            ["blender.struct.polybeam"] = "s:M1,12 L6,5 H15 M1,15 L6,8 H15",
            ["blender.preset.plane"] = "s:M2,3 V13 M8,3 V13 M14,3 V13 M5,8 H11",
            ["blender.preset.rotation"] = "s:M8,2 A6,6 0 1 1 2,8 M2,8 L1,5 M2,8 L5,7",
            ["blender.preset.depth"] = "s:M3,5 H11 V13 H3 Z M3,5 L6,2 H14 L11,5 M14,2 V10 L11,13",
            ["blender.preset.class"] = "sf:M2,2 H14 V14 H2 Z|M4,4 H8 V8 H4 Z M8,8 H12 V12 H8 Z",
            ["blender.preset.position"] = "s:M2,8 H14 M8,2 V14 M4,4 L12,12 M5,8 A3,3 0 0 1 8,5",
            ["blender.mesh.box"] = "s:M2,5 L8,2 L14,5 V11 L8,14 L2,11 Z M2,5 L8,8 L14,5 M8,8 V14",
            ["blender.mesh.cylinder"] = "s:M3,4 A5,2 0 1 0 13,4 A5,2 0 1 0 3,4 M3,4 V12 A5,2 0 0 0 13,12 V4",
            ["blender.mesh.sphere"] = "s:M8,2 A6,6 0 1 1 7.99,2 M2,8 A6,2 0 0 0 14,8",
            ["blender.mesh.extrude"] = "s:M2,10 H9 V14 H2 Z M2,10 L7,5 H14 L9,10 M14,5 V9 L9,14",
            ["blender.mesh.polyline"] = "s:M1,12 L5,4 L10,10 L15,3",
            ["blender.mesh.boolean"] = "s:M2,4 H10 V12 H2 Z M6,7 H14 V15 H6 Z",
            // DetailCraft (CadCraft Studio)
            ["detailcraft.struct.beamfromline"] = "s:M2,12 L14,4 M2,10 L12,3 M4,13 L14,6",
            ["detailcraft.part.attributes"] = "s:M3,3 H13 V13 H3 Z M5,6 H11 M5,9 H11 M5,12 H9",
            ["detailcraft.part.positionsettings"] = "s:M8,2 V14 M2,8 H14 M5,5 L11,11",
            ["detailcraft.struct.beam"] = "sf:M1,5 H15 M1,11 H15 M1,5 V11 M15,5 V11|M1,7.5 H15 V8.5 H1 Z",
            ["detailcraft.struct.column"] = "sf:M5,1 V15 M11,1 V15 M5,1 H11 M5,15 H11|M7.5,1 H8.5 V15 H7.5 Z",
            ["detailcraft.struct.plate"] = "sf:M2,12 L4,3 H12 L14,9 L9,14 Z|M2,12 L4,3 H12 L14,9 L9,14 Z",
            ["detailcraft.struct.polybeam"] = "s:M1,12 L6,5 H15 M1,15 L6,8 H15",
            ["detailcraft.preset.plane"] = "s:M2,3 V13 M8,3 V13 M14,3 V13 M5,8 H11",
            ["detailcraft.preset.rotation"] = "s:M8,2 A6,6 0 1 1 2,8 M2,8 L1,5 M2,8 L5,7",
            ["detailcraft.preset.depth"] = "s:M3,5 H11 V13 H3 Z M3,5 L6,2 H14 L11,5 M14,2 V10 L11,13",
            ["detailcraft.preset.class"] = "sf:M2,2 H14 V14 H2 Z|M4,4 H8 V8 H4 Z M8,8 H12 V12 H8 Z",
            ["detailcraft.preset.position"] = "s:M2,8 H14 M8,2 V14 M4,4 L12,12 M5,8 A3,3 0 0 1 8,5",
            ["blender.scene.info"] = "s:" + Page,
            ["blender.object.objects"] = "s:M2,3 H14 L9,9 V14 L7,13 V9 Z",
            ["blender.object.selected"] = "s:M2,2 H14 V14 H2 Z M5,8 L7,10 L11,5",
            ["blender.object.info"] = "s:M8,1.5 A6.5,6.5 0 1 1 7.99,1.5 M8,7 V12 M8,4.5 V5",
            ["blender.object.getprop"] = "t:@?",
            ["blender.object.setprop"] = "t:@=",
            ["blender.object.delete"] = "s:M3,4 H13 M6,4 V2 H10 V4 M4,4 L5,14 H11 L12,4 M7,7 V11 M9,7 V11",
            ["blender.script.python"] = "t:py",
            ["blender.scene.update"] = "s:M13,8 A5,5 0 1 1 8,3 M8,3 L10.5,1 M8,3 L10.5,5",
            ["blender.scene.save"] = "s:M2,2 H12 L14,4 V14 H2 Z M5,2 V6 H11 V2 M5,14 V10 H11 V14",
        };

        /// <summary>Creates the icon of a node (size in px, colored with the brush).</summary>
        public static FrameworkElement Create(NodeInfo info, Brush brush, double size = 16)
        {
            string def = null;
            if (info != null && !Map.TryGetValue(info.Id, out def)) def = NodeRegistry.IconOf(info.Id);
            if (def == null && info != null && Parametrus.Core.Nodes.ComponentLibrary.Find(info.Id) != null)
            {
                var sym = Parametrus.Core.Nodes.ComponentLibrary.Find(info.Id)?.Symbol;
                def = "t:" + (string.IsNullOrWhiteSpace(sym) ? "★" : sym.Trim());
            }
            if (def == null) return Text(Theme.Glyph(info?.Category), brush, size);
            try
            {
                if (def.StartsWith("t:", StringComparison.Ordinal)) return Text(def.Substring(2), brush, size);
                var canvas = new Canvas { Width = 16, Height = 16 };
                if (def.StartsWith("sf:", StringComparison.Ordinal))
                {
                    var parts = def.Substring(3).Split('|');
                    canvas.Children.Add(Fill(parts[1], brush, 0.85));
                    canvas.Children.Add(Stroke(parts[0], brush));
                }
                else if (def.StartsWith("f:", StringComparison.Ordinal)) canvas.Children.Add(Fill(def.Substring(2), brush, 1));
                else canvas.Children.Add(Stroke(def.Substring(2), brush));
                return new Viewbox { Width = size, Height = size, Child = canvas, SnapsToDevicePixels = true };
            }
            catch (FormatException)
            {
                return Text(Theme.Glyph(info?.Category), brush, size);
            }
        }

        public static bool Has(string id) => id != null && (Map.ContainsKey(id) || NodeRegistry.IconOf(id) != null);

        /// <summary>All icon definitions parse (used by a self check at startup in debug builds).</summary>
        public static IEnumerable<string> InvalidIcons()
        {
            foreach (var kv in Map)
            {
                if (kv.Value.StartsWith("t:", StringComparison.Ordinal)) continue;
                var body = kv.Value.Substring(kv.Value.IndexOf(':') + 1);
                bool ok = true;
                foreach (var part in body.Split('|'))
                    try { Geometry.Parse(part); } catch { ok = false; }
                if (!ok) yield return kv.Key;
            }
        }

        private static Path Stroke(string data, Brush brush) => new Path
        {
            Data = Geometry.Parse(data), Stroke = brush, StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        };

        private static Path Fill(string data, Brush brush, double opacity) => new Path { Data = Geometry.Parse(data), Fill = brush, Opacity = opacity };

        private static FrameworkElement Text(string text, Brush brush, double size)
        {
            var len = text?.Length ?? 1;
            var fs = len <= 1 ? size * 0.95 : len == 2 ? size * 0.7 : len == 3 ? size * 0.5 : size * 0.4;
            return new Border
            {
                Width = size, Height = size,
                Child = new TextBlock
                {
                    Text = text, Foreground = brush, FontSize = fs, FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
                }
            };
        }
    }
}
