// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Parametrus.Core.Modeling;
using T3D = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;
using TSMUI = Tekla.Structures.Model.UI;

namespace Parametrus.Tekla
{
    /// <summary>Direct access to the parts of the open Tekla model. Ids are GUIDs, coordinates global.</summary>
    public sealed class TeklaModelAccess : IModelAccess
    {
        public string HostName => "Tekla";
        public bool HasClasses => true;

        private static T Global<T>(Func<T> read)
        {
            try
            {
                TeklaContext.EnsureConnected();
                using (TeklaContext.GlobalCoordinates()) return read();
            }
            catch (ModelActionException) { throw; }
            catch (Exception ex) { throw new ModelActionException("Tekla: " + ex.Message); }
        }

        public string ModelName() => Global(() =>
        {
            var info = TeklaContext.Model.GetInfo();
            return System.IO.Path.Combine(info.ModelPath ?? "", info.ModelName ?? "");
        });

        // ------------------------------------------------------------------ read

        private static bool IsListed(TSM.ModelObject o) => o is TSM.Part || o is TSM.BoltGroup;

        public ModelList List(ModelQuery q) => Global(() =>
        {
            var before = TSM.ModelObjectEnumerator.AutoFetch;
            TSM.ModelObjectEnumerator.AutoFetch = true;       // all attributes with the enumeration, not one call per part
            try
            {
                var result = new ModelList();
                foreach (var o in q.SelectedOnly ? Selected() : All())
                {
                    if (!q.Matches(Brief(o))) continue;
                    if (result.Total >= q.Offset && result.Parts.Count < q.Limit) result.Parts.Add(Describe(o));
                    result.Total++;
                }
                return result;
            }
            finally { TSM.ModelObjectEnumerator.AutoFetch = before; }
        });

        private static IEnumerable<TSM.ModelObject> All()
        {
            var selector = TeklaContext.Model.GetModelObjectSelector();
            return ObjectTypes.Enums(TeklaObjectType.Part).Concat(ObjectTypes.Enums(TeklaObjectType.Bolt))
                .SelectMany(t => TeklaContext.Enumerate<TSM.ModelObject>(selector.GetAllObjectsWithType(t))).Where(IsListed);
        }

        /// <summary>Selected parts and bolt groups; a selected assembly stands for its parts.</summary>
        private static List<TSM.ModelObject> Selected()
        {
            var list = new List<TSM.ModelObject>();
            var seen = new HashSet<Guid>();
            void Add(TSM.ModelObject o)
            {
                if (o is TSM.Assembly a)
                {
                    Add(a.GetMainPart());
                    foreach (var s in TeklaContext.Enumerate<TSM.ModelObject>(a.GetSecondaries().GetEnumerator())) Add(s);
                    foreach (var s in TeklaContext.Enumerate<TSM.ModelObject>(a.GetSubAssemblies().GetEnumerator())) Add(s);
                }
                else if (o != null && IsListed(o) && seen.Add(o.Identifier.GUID)) list.Add(o);
            }
            foreach (var o in TeklaContext.Enumerate<TSM.ModelObject>(new TSMUI.ModelObjectSelector().GetSelectedObjects())) Add(o);
            return list;
        }

        public IReadOnlyList<ModelPart> Get(IReadOnlyList<string> ids) => Global(() =>
            (IReadOnlyList<ModelPart>)ids.Select(id => Find(id)).Select(o => o == null ? null : Describe(o)).ToList());

        private static TSM.ModelObject Find(string id)
        {
            var o = Guid.TryParse(id, out var g) ? TeklaContext.Select(g) : null;
            return o != null && IsListed(o) ? o : null;
        }

        public int Select(IReadOnlyList<string> ids) => Global(() =>
        {
            var list = new ArrayList(ids.Select(Find).Where(o => o != null).ToArray());
            new TSMUI.ModelObjectSelector().Select(list);
            return list.Count;
        });

        private static string TypeOf(TSM.ModelObject o)
        {
            switch (o)
            {
                case TSM.Beam b: return b.Type == TSM.Beam.BeamTypeEnum.COLUMN ? "column" : "beam";
                case TSM.ContourPlate _: return "plate";
                case TSM.BoltGroup _: return "bolts";
                default: return o.GetType().Name.ToLowerInvariant();
            }
        }

        /// <summary>What the filters need, without further calls to Tekla.</summary>
        private static ModelPart Brief(TSM.ModelObject o)
        {
            var r = new ModelPart { Id = o.Identifier.GUID.ToString(), Type = TypeOf(o) };
            if (o is TSM.Part p)
            {
                r.Name = p.Name; r.Profile = p.Profile.ProfileString; r.Material = p.Material.MaterialString; r.Class = p.Class;
                r.CanChangeSection = true;
            }
            else if (o is TSM.BoltGroup b)
            {
                r.Profile = "M" + b.BoltSize.ToString("0.#", CultureInfo.InvariantCulture); r.Material = b.BoltStandard;
                r.SectionNote = "bolt groups can only be read, deleted and given attributes";
            }
            return r;
        }

        private static ModelPart Describe(TSM.ModelObject o)
        {
            var r = Brief(o);
            if (o is TSM.Beam b) { r.Start = Xyz(b.StartPoint); r.End = Xyz(b.EndPoint); }
            var contour = (o as TSM.ContourPlate)?.Contour ?? (o as TSM.PolyBeam)?.Contour;
            if (contour != null) r.Outline = TeklaContext.Enumerate<T3D.Point>(contour.ContourPoints.GetEnumerator()).Select(Xyz).ToList();
            if (o is TSM.Part p)
            {
                try
                {
                    var solid = p.GetSolid();
                    if (solid != null) r.Box = Xyz(solid.MinimumPoint).Concat(Xyz(solid.MaximumPoint)).ToArray();
                }
                catch (Exception) { /* a part without a valid solid is still listed */ }
            }
            r.Properties = new Dictionary<string, string>();
            foreach (DictionaryEntry kv in Attributes(o))
                if (!((string)kv.Key).StartsWith("PRMTRS_", StringComparison.OrdinalIgnoreCase))
                    r.Properties[(string)kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
            var father = o.GetFatherComponent();
            if (father != null && father.Identifier.IsValid()) r.Component = father.Identifier.GUID.ToString();
            if (GraphMarker.IsSet(o) || (r.Component != null && GraphMarker.IsSet(father))) r.Origin = "graph";
            return r;
        }

        private static double[] Xyz(T3D.Point p) => new[] { p.X, p.Y, p.Z };

        private static Hashtable Attributes(TSM.ModelObject o)
        {
            var t = new Hashtable();
            o.GetAllUserProperties(ref t);
            return t ?? new Hashtable();
        }

        // ------------------------------------------------------------------ write

        /// <summary>
        /// Tekla cannot take back a half written step itself: on an error the part done so far is committed as one undo step
        /// and reported, so the user can undo it.
        /// </summary>
        public ModelApplyResult Apply(IReadOnlyList<ModelOp> ops, string label) => Global(() =>
        {
            var result = new ModelApplyResult();
            var written = false;
            try
            {
                foreach (var op in ops)
                {
                    if (op.Creates)
                    {
                        var p = Create(op);
                        if (!p.Insert()) throw new InvalidOperationException($"the {TypeOf(p)} could not be created. Check profile and material.");
                        written = true;
                        result.Created.Add(p.Identifier.GUID.ToString());
                    }
                    else
                        foreach (var id in op.Ids)
                        {
                            var o = Find(id) ?? throw new InvalidOperationException($"part {id} not found.");
                            Change(o, op);
                            written = true;
                        }
                    result.Applied++;
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                result.RolledBack = !written;
            }
            if (written) Commit(label);
            return result;
        });

        private static void Commit(string label)
        {
            try { CommitNamed(label); }
            catch (MissingMethodException) { TeklaContext.Model.CommitChanges(); }      // Open API of an older Tekla version
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void CommitNamed(string label) => TeklaContext.Model.CommitChanges(label);

        /// <summary>New part with the defaults of the Beam, Column and Contour Plate nodes.</summary>
        private static TSM.Part Create(ModelOp op)
        {
            TSM.Part p;
            if (op.Kind == ModelOpKind.CreatePlate)
            {
                var plate = new TSM.ContourPlate();
                foreach (var c in op.Outline) plate.AddContourPoint(new TSM.ContourPoint(new T3D.Point(c[0], c[1], c[2]), new TSM.Chamfer()));
                plate.Profile.ProfileString = "PL" + op.Thickness.ToString("0.###", CultureInfo.InvariantCulture);
                p = plate;
            }
            else
            {
                p = new TSM.Beam(op.Kind == ModelOpKind.CreateColumn ? TSM.Beam.BeamTypeEnum.COLUMN : TSM.Beam.BeamTypeEnum.BEAM)
                {
                    StartPoint = new T3D.Point(op.Start[0], op.Start[1], op.Start[2]),
                    EndPoint = new T3D.Point(op.End[0], op.End[1], op.End[2]),
                };
                p.Profile.ProfileString = op.Profile;
                p.Position.Plane = TSM.Position.PlaneEnum.MIDDLE;
                p.Position.Rotation = TSM.Position.RotationEnum.TOP;
            }
            p.Position.Depth = TSM.Position.DepthEnum.MIDDLE;
            p.Material.MaterialString = op.Material ?? "S355JR";
            p.Class = op.Class ?? "3";
            if (op.Name != null) p.Name = op.Name;
            return p;
        }

        private static void Change(TSM.ModelObject o, ModelOp op)
        {
            switch (op.Kind)
            {
                case ModelOpKind.Delete:
                    if (!o.Delete()) throw new InvalidOperationException($"{TypeOf(o)} {o.Identifier.GUID} could not be deleted.");
                    return;
                case ModelOpKind.SetProperty:
                    if (!SetAttribute(o, op.Property, op.Value)) throw new InvalidOperationException($"attribute {op.Property} could not be written.");
                    return;
            }
            if (!(o is TSM.Part p)) throw new InvalidOperationException($"{TypeOf(o)} {o.Identifier.GUID} is not a part.");
            if (op.Profile != null) p.Profile.ProfileString = op.Profile;
            if (op.Material != null) p.Material.MaterialString = op.Material;
            if (op.Class != null) p.Class = op.Class;
            if (op.Name != null) p.Name = op.Name;
            if (!p.Modify()) throw new InvalidOperationException($"{TypeOf(o)} {o.Identifier.GUID} could not be changed. Check profile and material.");
        }

        /// <summary>A user attribute has a fixed type (text, integer, number): the type it has now, else the type of the value.</summary>
        private static bool SetAttribute(TSM.ModelObject o, string name, object value)
        {
            var now = Attributes(o)[name];
            if (value is bool b) value = b ? 1.0 : 0.0;
            if (value is double d)
            {
                if (now is string) return o.SetUserProperty(name, d.ToString("R", CultureInfo.InvariantCulture));
                var whole = Math.Abs(d) < int.MaxValue && d == Math.Floor(d);
                return whole && !(now is double) ? o.SetUserProperty(name, (int)d) : o.SetUserProperty(name, d);
            }
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            if (now is int && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return o.SetUserProperty(name, i);
            if (now is double && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return o.SetUserProperty(name, x);
            return o.SetUserProperty(name, text);
        }
    }
}
