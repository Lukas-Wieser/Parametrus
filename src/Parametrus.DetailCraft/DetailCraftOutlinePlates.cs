// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Bridge;
using Parametrus.Core.Geometry;

namespace Parametrus.DetailCraft
{
    /// <summary>
    /// Plates of any outline. No tool takes an outline, so the plate is drawn flat on the first level with DetailCraft's
    /// "Plate by outline" command (the "ui_" tools) and then moved to its place with member_set, which keeps the outline.
    /// The key remembers where DetailCraft put the plate's line in the drawing plane, so a later move needs no redrawing.
    /// </summary>
    public sealed partial class DetailCraftClient
    {
        private const string Switch = "Settings > DetailCraft > Assistants > \"Press buttons and take pictures of the window\"";

        /// <summary>A rectangle is one plate member; other outlines are drawn, or split when the window may not be used.</summary>
        private JsonNode Plate(JsonObject a)
        {
            DcPlateShape shape;
            try
            {
                shape = DetailCraftPlates.Shape((a["points"] as JsonArray ?? new JsonArray()).Select(P).ToList(), (string)a["profile"],
                    (string)a["depth"], D(a["depth_offset"]));
            }
            catch (ArgumentException ex) { throw new BridgeException(ex.Message); }

            var parts = DetailCraftPlates.Rectangles(shape);
            JsonObject answer;
            if ((parts == null || parts.Count > 1) && Studio.HasTool("detail_ui_run"))
                answer = OutlinePlate(a, shape);
            else
            {
                if (parts == null) throw new BridgeException($"This outline needs {Switch}. Without it DetailCraft takes only rectangles and right-angled outlines.");
                answer = Many("plate", "plate", a, parts);
                if (parts.Count > 1)
                    answer["warning"] = ((string)answer["warning"] + $" Split into {parts.Count} plates; switch on {Switch} to get one plate.").Trim();
            }
            if ((a["chamfers"] as JsonArray)?.Any(c => D(c) > 0) == true)
                answer["warning"] = ((string)answer["warning"] + " Plate chamfers are not applied in DetailCraft.").Trim();
            return answer;
        }

        /// <summary>A key of a drawn plate has the hash "o;shape;place;startX;startY;endX;endY;side".</summary>
        private static bool IsOutline(DcKey key) => key.Hash.StartsWith("o;", StringComparison.Ordinal);

        private JsonObject OutlinePlate(JsonObject a, DcPlateShape shape)
        {
            var name = (string)a["label"] ?? "";
            if (name.Length > 40) name = name.Substring(0, 40);
            var fields = new JsonObject { ["name"] = name, ["position"] = "middle" };
            var material = (string)a["material"];
            if (!string.IsNullOrWhiteSpace(material)) fields["material"] = material;
            if (int.TryParse((string)a["props"]?["Phase"], out var phase) && phase >= 1) fields["phase"] = phase;

            var text = string.Join("; ", shape.Points.Select(p => Num(p.a) + "," + Num(p.b)));
            // to 0.1 mm: a plate that was only moved or turned gives the same numbers again, but for the last digits
            var shapeHash = Hash(Num(shape.Thickness) + ":" + string.Join(";", shape.Points.Select(p => Coarse(p.a) + "," + Coarse(p.b))));
            var placeHash = Hash(fields.ToJsonString() + string.Join(",", new[] { shape.At(0, 0), shape.At(1000, 0), shape.At(0, 1000) }.Select(p => Num(p.X) + " " + Num(p.Y) + " " + Num(p.Z))));

            var names = ((string)a["name"])?.Split('|') ?? new string[0];
            var previous = names.Length == 1 ? DcKey.Parse(names[0]) : null;
            var warning = "";
            if (previous != null && IsOutline(previous))
            {
                var h = previous.Hash.Split(';');
                var now = Read(previous.Id);
                if (h.Length == 8 && h[1] == shapeHash && previous.Type == "plate" && previous.Matches(now))
                {
                    var drawn = (S(h[3]), S(h[4]), S(h[5]), S(h[6]), Side: h[7] == "-" ? -1 : 1);
                    return Move(previous.Id, shape, fields, drawn.Item1, drawn.Item2, drawn.Item3, drawn.Item4, drawn.Side, shapeHash, placeHash, h[2] != placeHash, warning);
                }
                if (now != null && !previous.Matches(now))
                    warning = $"DetailCraft member {previous.Id} is not the one this node made (moved there, or another model): left as it is, a new one was created.";
            }

            // a changed outline is drawn anew; what was there goes once the new plate stands
            var id = Draw(shape.Thickness, text);
            try
            {
                var made = Read(id);
                Point3 start = P(made["start"]), end = P(made["end"]);
                var side = SideOf(shape, start, end, (string)made["profile"]);
                var answer = Move(id, shape, fields, start.X, start.Y, end.X, end.Y, side, shapeHash, placeHash, true, warning);
                if (names.Length > 0) Delete(new JsonObject { ["names"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()) });
                return answer;
            }
            catch
            {
                // it would be remembered nowhere
                try { Tool("detail_member_delete", new JsonObject { ["ids"] = new JsonArray(id) }); }
                catch (Exception) { /* the first error is the one to report */ }
                throw;
            }
        }

        /// <summary>Puts the drawn plate from the drawing plane into its place (keeps the outline, holes and welds).</summary>
        private JsonObject Move(string id, DcPlateShape shape, JsonObject fields, double sx, double sy, double ex, double ey, int side,
            string shapeHash, string placeHash, bool write, string warning)
        {
            var profile = new DcProfile("PL" + Num(shape.Thickness), shape.Thickness, 0, 0);
            var p = DcPlacement.Flat(shape.At(sx, sy), shape.At(ex, ey), shape.N * side, profile);
            if (write)
            {
                var set = (JsonObject)fields.DeepClone();
                set["id"] = id;
                set["start"] = BridgeJson.J(p.Start);
                set["end"] = BridgeJson.J(p.End);
                set["rotation"] = p.Rotation;
                Tool("detail_member_set", set);
            }
            var hash = string.Join(";", "o", shapeHash, placeHash, Num(sx), Num(sy), Num(ex), Num(ey), side < 0 ? "-" : "+");
            return Answer(id, "plate", p, hash, (string)Read(id)?["mark"], warning);
        }

        /// <summary>
        /// Checks the drawn plate against what was typed and says which side is up: DetailCraft turns a plate over when
        /// more straight edge lies on its upper side than on its lower side (plateFromWorld in its plate.js).
        /// </summary>
        private static int SideOf(DcPlateShape shape, Point3 start, Point3 end, string profile)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y, length = Math.Sqrt(dx * dx + dy * dy);
            var cut = (profile ?? "").LastIndexOf('x');
            double width = 0;
            var ok = length > 0 && cut > 0 && double.TryParse(profile.Substring(cut + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out width);
            var local = ok ? shape.Points.Select(p => (x: ((p.a - start.X) * dx + (p.b - start.Y) * dy) / length, y: (-(p.a - start.X) * dy + (p.b - start.Y) * dx) / length)).ToList() : null;
            if (!ok || Math.Abs(local.Min(q => q.x)) > 1 || Math.Abs(local.Max(q => q.x) - length) > 1
                || Math.Abs(local.Min(q => q.y) + width / 2) > 1 || Math.Abs(local.Max(q => q.y) - width / 2) > 1)
                throw new BridgeException("The plate DetailCraft drew does not have the size of the outline (are its units set to millimetres?).");

            double Straight(double y) => Enumerable.Range(0, local.Count).Select(i => (p: local[i], q: local[(i + 1) % local.Count]))
                .Where(e => Math.Abs(e.p.y - y) < 0.05 && Math.Abs(e.q.y - y) < 0.05).Sum(e => Math.Abs(e.q.x - e.p.x));
            return Straight(width / 2) > Straight(-width / 2) + 1 ? -1 : 1;
        }

        /// <summary>Draws the outline on the first level with "Plate by outline" and returns the new member's id.</summary>
        private string Draw(double thickness, string points)
        {
            if (points.Length > 2000) throw new BridgeException("The outline has too many points for DetailCraft's input box.");
            var before = PlateIds();
            Tool("detail_ui_run", new JsonObject { ["command"] = "tool:shape" });
            try
            {
                Type("#dc-shape-plane", "z:0");
                Type("#dc-shape-t", Num(thickness));
                var (finish, add) = ShapeButtons();
                Type("#dc-shape-type", points, false);
                Tool("detail_ui_press", new JsonObject { ["id"] = add });
                Tool("detail_ui_press", new JsonObject { ["id"] = finish });
            }
            finally
            {
                try { Tool("detail_ui_run", new JsonObject { ["command"] = "tool:select" }); }
                catch (Exception) { /* the first error is the one to report */ }
            }
            var made = PlateIds().Except(before).ToList();
            if (made.Count != 1) throw new BridgeException("DetailCraft did not make the plate (do the edges of the outline cross?). Its status line says why.");
            return made[0];
        }

        private void Type(string id, string text, bool enter = true) =>
            Tool("detail_ui_type", new JsonObject { ["id"] = id, ["text"] = text, ["enter"] = enter });

        /// <summary>
        /// "Make the plate" and "Add points" have no fixed id (theirs is the label, in the person's language): they are
        /// the first button after the pick step box and after the points box.
        /// </summary>
        private (string Finish, string Add) ShapeButtons()
        {
            var ids = new List<string>();
            for (int offset = 0; ;)
            {
                var page = Tool("detail_ui_list", new JsonObject { ["offset"] = offset, ["limit"] = 300 });
                ids.AddRange((page["controls"] as JsonArray ?? new JsonArray()).Select(c => (string)c["id"]));
                string After(string box)
                {
                    var i = ids.IndexOf(box);
                    return i < 0 ? null : ids.Skip(i + 1).FirstOrDefault(x => x.StartsWith("button:", StringComparison.Ordinal));
                }
                string finish = After("#dc-shape-step"), add = After("#dc-shape-type");
                if (finish != null && add != null) return (finish, add);
                if (page["next_offset"] == null) throw new BridgeException("DetailCraft's \"Plate by outline\" panel is not on screen: open the Properties panel.");
                offset = (int)page["next_offset"];
            }
        }

        private List<string> PlateIds()
        {
            var ids = new List<string>();
            for (int offset = 0; ; offset += 1000)
            {
                var page = Tool("detail_parts_list", new JsonObject { ["type"] = "plate", ["offset"] = offset, ["limit"] = 1000 }) as JsonObject;
                var rows = page?.Select(p => p.Value).OfType<JsonArray>().FirstOrDefault() ?? new JsonArray();
                ids.AddRange(rows.SelectMany(r => r["ids"] as JsonArray ?? new JsonArray()).Select(x => (string)x));
                if (rows.Count < 1000) return ids;
            }
        }

        private static string Coarse(double v) => (Math.Round(v, 1) + 0.0).ToString(CultureInfo.InvariantCulture);   // + 0.0: no "-0"
        private static double S(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        private static string Num(double v) => (Math.Round(v, 3) + 0.0).ToString("0.###", CultureInfo.InvariantCulture);
    }
}
