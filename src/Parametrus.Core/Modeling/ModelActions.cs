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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Parametrus.Core.Modeling
{
    /// <summary>The user's setting "direct model changes by an agent".</summary>
    public enum ModelChangeMode
    {
        /// <summary>No direct access to the model at all (default).</summary>
        Off,
        /// <summary>Every change is confirmed by the user in the editor.</summary>
        Confirm,
        /// <summary>Changes are written at once; deleting and large changes are still confirmed.</summary>
        Direct,
    }

    /// <summary>What the editor shows before a change is written.</summary>
    public sealed class ModelConfirmation
    {
        public string Host { get; set; }
        public string Model { get; set; }
        /// <summary>The agent's short reason ("" when it gave none).</summary>
        public string Reason { get; set; }
        public int Parts { get; set; }
        public int Deletes { get; set; }
        /// <summary>One line per change.</summary>
        public IReadOnlyList<string> Lines { get; set; }
        /// <summary>What an approval for the whole request would also cover ("change", "create", "create and change"); null = only deletions, nothing to offer.</summary>
        public string FollowUps { get; set; }
    }

    /// <summary>The user's answer to a <see cref="ModelConfirmation"/>.</summary>
    public enum ModelAnswer
    {
        Discard,
        /// <summary>Write this change; the next one is asked again.</summary>
        Once,
        /// <summary>Write this change and the follow-up calls of the same request (see <see cref="ModelApproval"/>).</summary>
        Request,
    }

    /// <summary>
    /// The user's approval for one request to the agent that takes several calls. The editor does not see the conversation, so the approval is
    /// a token the agent gets with the answer and passes on. Its limits do not depend on the agent: one host and model, only the kinds
    /// of change the user has seen, never deleting, <see cref="ModelActions.ApprovalMinutes"/> minutes and <see cref="ModelActions.ApprovalParts"/> parts.
    /// </summary>
    public sealed class ModelApproval
    {
        internal string Token, Model;
        internal bool Change, Create;
        internal readonly HashSet<string> Created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string Host { get; internal set; }
        public DateTime UntilUtc { get; internal set; }
        public int PartsLeft { get; internal set; }
    }

    /// <summary>Why a model request is refused; the text goes back to the agent.</summary>
    public sealed class ModelActionException : Exception
    {
        public ModelActionException(string message) : base(message) { }
    }

    /// <summary>
    /// The rules of the direct model tools, the same for every host: the user's setting, preview before apply, parts that
    /// belong to a graph stay untouched, confirmation in the editor, one undo step per call. Runs on the editor's UI thread.
    /// Requests and answers are JSON: {"action": "get" | "select" | "preview" | "patch" | "delete", "host"?: ..., ...}.
    /// </summary>
    public sealed class ModelActions
    {
        /// <summary>Most parts one change may touch.</summary>
        public const int MaxParts = 200;
        /// <summary>From this many parts on a change is confirmed even in <see cref="ModelChangeMode.Direct"/>.</summary>
        public const int ConfirmFrom = 21;
        /// <summary>How long an approval for a whole request lasts, and how many parts it covers (the first call included).</summary>
        public const int ApprovalMinutes = 10, ApprovalParts = 500;
        private const int MaxProposals = 20;

        /// <summary>Connected hosts with direct model access.</summary>
        public Func<IReadOnlyList<IModelAccess>> Hosts { get; set; }
        public Func<ModelChangeMode> Mode { get; set; }
        /// <summary>Ids of the parts the open graph manages in the given host.</summary>
        public Func<string, ICollection<string>> ManagedByGraph { get; set; }
        /// <summary>True while the editor solves the graph (the solution writes to the model itself).</summary>
        public Func<bool> Busy { get; set; }
        /// <summary>Asks the user. Without it, changes that need a confirmation are refused.</summary>
        public Func<ModelConfirmation, Task<ModelAnswer>> Confirm { get; set; }
        /// <summary>YOLO mode: the user allowed everything in this host and model (arguments) for the open project, deleting included.</summary>
        public Func<string, string, bool> Yolo { get; set; }
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
        /// <summary>One entry per applied change (old and new state), e.g. for a log file.</summary>
        public Action<JsonObject> Log { get; set; }

        private sealed class Proposal
        {
            public string Token, Host, Model, OpsHash;
            public Dictionary<string, string> Revisions;
        }

        private readonly List<Proposal> _proposals = new List<Proposal>();
        private bool _asking;
        private int _counter;
        private ModelApproval _approval;

        /// <summary>The running approval for a whole request, or null.</summary>
        public ModelApproval Approval => _approval != null && UtcNow() < _approval.UntilUtc && _approval.PartsLeft > 0 ? _approval : null;

        /// <summary>Ends the approval at once.</summary>
        public void RevokeApproval() => _approval = null;

        public async Task<JsonObject> Handle(JsonObject request)
        {
            var mode = Mode?.Invoke() ?? ModelChangeMode.Off;
            if (mode == ModelChangeMode.Off)
                throw new ModelActionException("Direct model changes are switched off. The user can allow them in the editor: AI agent > Connect AI agent > Direct model changes. Do not work around this; changes can also be made through the graph.");
            // also for reading: the solution holds the connection to the host, and in Tekla the work plane
            if (Busy?.Invoke() == true) throw new ModelActionException("The editor is solving the graph; try again when it has finished.");
            var host = PickHost(Str(request, "host"));
            switch (Str(request, "action"))
            {
                case "get": return Get(host, request);
                case "select": return Select(host, request);
                case "preview": return Preview(host, mode, request);
                case "patch": return await Write(host, mode, request, false);
                case "delete": return await Write(host, mode, request, true);
                default: throw new ModelActionException("Unknown model action.");
            }
        }

        private IModelAccess PickHost(string name)
        {
            var hosts = Hosts?.Invoke() ?? new IModelAccess[0];
            if (hosts.Count == 0)
                throw new ModelActionException("No program with direct model access is connected to the editor (Tekla Structures, FreeCAD or Blender). For DetailCraft use CadCraft Studio's own MCP server.");
            var names = string.Join(", ", hosts.Select(h => h.HostName));
            if (string.IsNullOrEmpty(name))
                return hosts.Count == 1 ? hosts[0] : throw new ModelActionException($"Several programs are connected ({names}): give \"host\".");
            return hosts.FirstOrDefault(h => string.Equals(h.HostName, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ModelActionException($"'{name}' is not connected. Connected: {names}.");
        }

        // ------------------------------------------------------------------ read

        private JsonObject Get(IModelAccess host, JsonObject a)
        {
            var ids = Ids(a["ids"]);
            var managed = Managed(host);
            var result = new JsonObject { ["host"] = host.HostName, ["model"] = host.ModelName() };
            List<ModelPart> parts;
            if (ids.Count > 0)
            {
                if (ids.Count > 200) throw new ModelActionException("At most 200 ids per call.");
                var found = host.Get(ids);
                parts = found.Where(p => p != null).ToList();
                var missing = ids.Where((id, i) => found[i] == null).ToList();
                if (missing.Count > 0) result["missing"] = new JsonArray(missing.Select(x => (JsonNode)x).ToArray());
                result["total"] = parts.Count;
            }
            else
            {
                var scope = (Str(a, "scope") ?? "selection").ToLowerInvariant();
                if (scope != "selection" && scope != "all") throw new ModelActionException("\"scope\" is \"selection\" (default) or \"all\".");
                var list = host.List(new ModelQuery
                {
                    SelectedOnly = scope == "selection",
                    Type = Str(a, "type"), Name = Str(a, "name"), Profile = Str(a, "profile"),
                    Offset = Math.Max(0, Int(a, "offset", 0)), Limit = Math.Min(200, Math.Max(1, Int(a, "limit", 50))),
                });
                parts = list.Parts;
                result["scope"] = scope;
                result["total"] = list.Total;
            }
            var json = new JsonArray();
            foreach (var p in parts)
            {
                var o = p.ToJson();
                if (IsFromGraph(p, managed)) o["from_graph"] = true;
                json.Add(o);
            }
            result["parts"] = json;
            return result;
        }

        private JsonObject Select(IModelAccess host, JsonObject a)
        {
            var ids = Ids(a["ids"]);
            if (a["ids"] == null) throw new ModelActionException("\"ids\" is required (an empty list clears the selection).");
            return new JsonObject { ["host"] = host.HostName, ["selected"] = host.Select(ids) };
        }

        private static bool IsFromGraph(ModelPart p, ICollection<string> managed) =>
            !string.IsNullOrEmpty(p.Origin) || managed.Contains(p.Id) || (p.Component != null && managed.Contains(p.Component));

        private ICollection<string> Managed(IModelAccess host) =>
            new HashSet<string>(ManagedByGraph?.Invoke(host.HostName) ?? (ICollection<string>)new string[0], StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------ write

        private sealed class Plan
        {
            public List<ModelOp> Ops;
            public List<string> Lines = new List<string>();
            public Dictionary<string, string> Revisions = new Dictionary<string, string>();
            public JsonArray Before = new JsonArray();
            public int Parts, Deletes;
        }

        private static JsonArray Ops(JsonObject a) => a["ops"] is JsonArray ops && ops.Count > 0 ? ops : throw new ModelActionException("\"ops\" is required: a list of operations.");

        private static JsonObject Describe(IModelAccess host, string model, Plan plan) => new JsonObject
        {
            ["host"] = host.HostName, ["model"] = model, ["parts"] = plan.Parts,
            ["changes"] = new JsonArray(plan.Lines.Select(x => (JsonNode)x).ToArray()),
        };

        /// <summary>Why this change may be written without a question ("yolo", "request", "direct"), or null when the user has to be asked.</summary>
        private string AllowedBy(IModelAccess host, string model, ModelChangeMode mode, Plan plan, string approval)
        {
            if (Yolo?.Invoke(host.HostName, model) == true) return "yolo";
            if (plan.Deletes > 0) return null;
            if (mode == ModelChangeMode.Direct && plan.Parts < ConfirmFrom) return "direct";
            var ap = Approval;
            if (ap == null || approval != ap.Token || ap.Host != host.HostName || ap.Model != model || plan.Parts > ap.PartsLeft) return null;
            if (plan.Ops.Any(o => o.Creates) && !ap.Create) return null;
            // parts made under this approval may be changed as well
            if (!ap.Change && plan.Ops.Any(o => !o.Creates && !o.Ids.All(ap.Created.Contains))) return null;
            return "request";
        }

        private JsonObject Preview(IModelAccess host, ModelChangeMode mode, JsonObject a)
        {
            var ops = Ops(a);
            var model = host.ModelName();
            var plan = MakePlan(host, ops);
            var opsHash = Hash(ops.ToJsonString());
            var token = Hash(opsHash + model + host.HostName + (++_counter).ToString(CultureInfo.InvariantCulture)).Substring(0, 12);
            _proposals.Add(new Proposal { Token = token, Host = host.HostName, Model = model, OpsHash = opsHash, Revisions = plan.Revisions });
            if (_proposals.Count > MaxProposals) _proposals.RemoveAt(0);
            var result = Describe(host, model, plan);
            result["applied"] = false;
            result["proposal"] = token;
            result["next"] = "Preview only. To write it call " + (plan.Deletes > 0 ? "model_delete" : "model_patch") + " with the same ops and proposal=\"" + token + "\""
                + (AllowedBy(host, model, mode, plan, Str(a, "approval")) == null ? "; the user is then asked in the editor to confirm." : ".");
            return result;
        }

        private async Task<JsonObject> Write(IModelAccess host, ModelChangeMode mode, JsonObject a, bool deleting)
        {
            var opsJson = Ops(a);
            var model = host.ModelName();
            var opsHash = Hash(opsJson.ToJsonString());
            var plan = MakePlan(host, opsJson);
            if (plan.Deletes > 0 && !deleting) throw new ModelActionException("These ops delete parts: use model_delete (it also takes the other ops of the same request). Nothing was written.");
            if (plan.Deletes == 0 && deleting) throw new ModelActionException("There is no delete op: use model_patch. Nothing was written.");

            var tok = Str(a, "proposal");
            var proposal = _proposals.FirstOrDefault(p => p.Token == tok);
            if (proposal == null || proposal.OpsHash != opsHash || proposal.Host != host.HostName)
                throw new ModelActionException("First call model_preview to get the list of changes and its proposal token, then repeat the same ops here with proposal=<token>.");
            CheckUnchanged(proposal, model, plan);

            var reason = OneLine(Str(a, "reason"));
            var allowedBy = AllowedBy(host, model, mode, plan, Str(a, "approval"));
            var answer = ModelAnswer.Once;
            if (allowedBy == null)
            {
                if (_asking) throw new ModelActionException("The editor is still waiting for the user's answer to the previous change.");
                if (Confirm == null) throw new ModelActionException("This change needs the user's confirmation, and this editor cannot ask for it.");
                bool creates = plan.Ops.Any(o => o.Creates), changes = plan.Ops.Any(o => !o.Creates && o.Kind != ModelOpKind.Delete);
                _asking = true;
                try
                {
                    answer = await Confirm(new ModelConfirmation
                    {
                        Host = host.HostName, Model = model, Reason = reason, Parts = plan.Parts, Deletes = plan.Deletes, Lines = plan.Lines,
                        FollowUps = creates && changes ? "create and change" : creates ? "create" : changes ? "change" : null,
                    });
                }
                finally { _asking = false; }
                if (answer == ModelAnswer.Discard)
                {
                    _proposals.Remove(proposal);
                    throw new ModelActionException("The user did not confirm the change; nothing was written. Do not retry without asking the user.");
                }
                // the user may have worked on while the question was open
                if (Busy?.Invoke() == true) throw new ModelActionException("The editor is solving the graph; try again when it has finished.");
                model = host.ModelName();
                plan = MakePlan(host, opsJson);
                CheckUnchanged(proposal, model, plan);
                allowedBy = "dialog";
                if (answer == ModelAnswer.Request && (creates || changes))
                    _approval = new ModelApproval
                    {
                        Token = Guid.NewGuid().ToString("N").Substring(0, 12), Host = host.HostName, Model = model, Change = changes, Create = creates,
                        UntilUtc = UtcNow().AddMinutes(ApprovalMinutes), PartsLeft = ApprovalParts,
                    };
            }

            _proposals.Remove(proposal);
            var approval = allowedBy == "request" || (allowedBy == "dialog" && answer == ModelAnswer.Request) ? _approval : null;
            var label = "Parametrus agent" + (string.IsNullOrWhiteSpace(reason) ? "" : ": " + (reason.Length > 60 ? reason.Substring(0, 60) : reason));
            var done = host.Apply(plan.Ops, label);
            if (approval != null)
            {
                approval.PartsLeft -= plan.Parts;
                approval.Created.UnionWith(done.Created);
                approval.Created.UnionWith(done.Renamed.Where(kv => approval.Created.Contains(kv.Key)).Select(kv => kv.Value).ToList());
            }
            Log?.Invoke(new JsonObject
            {
                ["host"] = host.HostName, ["model"] = model, ["reason"] = reason, ["allowed_by"] = allowedBy,
                ["ops"] = JsonNode.Parse(opsJson.ToJsonString()), ["before"] = plan.Before,
                ["created"] = new JsonArray(done.Created.Select(x => (JsonNode)x).ToArray()),
                ["renamed"] = new JsonObject(done.Renamed.Select(kv => new KeyValuePair<string, JsonNode>(kv.Key, kv.Value))), ["error"] = done.Error,
            });
            if (done.Error != null && done.RolledBack)
                throw new ModelActionException(host.HostName + ": " + done.Error + " Nothing was changed.");
            var result = Describe(host, model, plan);
            result["applied"] = done.Error == null;
            result["allowed_by"] = allowedBy;
            if (approval != null && Approval == approval)
            {
                result["approval"] = approval.Token;
                result["approval_note"] = "The user approved this whole request. Pass this approval only with further model_preview/model_patch calls that belong to the same request, never for a new one. "
                    + $"It ends at {approval.UntilUtc:HH:mm} UTC or after {approval.PartsLeft} more parts and never covers deleting.";
            }
            if (done.Created.Count > 0) result["created"] = new JsonArray(done.Created.Select(x => (JsonNode)x).ToArray());
            if (done.Renamed.Count > 0) result["renamed"] = new JsonObject(done.Renamed.Select(kv => new KeyValuePair<string, JsonNode>(kv.Key, kv.Value)));
            if (done.Error != null)
                result["error"] = $"{done.Error} Stopped after {done.Applied} of {plan.Ops.Count} operations, the failed one may be partly done; Undo in {host.HostName} takes them back. Read the parts again.";
            else result["undo"] = "One undo step in " + host.HostName + " (Ctrl+Z there).";
            return result;
        }

        private static void CheckUnchanged(Proposal proposal, string model, Plan plan)
        {
            if (proposal.Model != model) throw new ModelActionException($"Another model is open now ({model}) than at the preview ({proposal.Model}). Preview again.");
            if (plan.Revisions.Count != proposal.Revisions.Count || plan.Revisions.Any(r => !proposal.Revisions.TryGetValue(r.Key, out var v) || v != r.Value))
                throw new ModelActionException("Parts changed since the preview. Call model_preview again.");
        }

        private Plan MakePlan(IModelAccess host, JsonArray opsJson)
        {
            var plan = new Plan { Ops = opsJson.Select((n, i) => ParseOp(n, i, host)).ToList() };
            var ids = plan.Ops.SelectMany(o => o.Ids).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            plan.Parts = ids.Count + plan.Ops.Count(o => o.Creates);
            if (plan.Parts > MaxParts) throw new ModelActionException($"This would touch {plan.Parts} parts; one call may change at most {MaxParts}.");

            var parts = new Dictionary<string, ModelPart>(StringComparer.OrdinalIgnoreCase);
            if (ids.Count > 0)
            {
                var found = host.Get(ids);
                var missing = ids.Where((id, i) => found[i] == null).ToList();
                if (missing.Count > 0) throw new ModelActionException("Not found in " + host.HostName + ": " + string.Join(", ", missing) + ".");
                for (int i = 0; i < ids.Count; i++) parts[ids[i]] = found[i];
            }

            var managed = Managed(host);
            var locked = parts.Where(p => IsFromGraph(p.Value, managed)).Select(p => p.Value.Label).ToList();
            if (locked.Count > 0)
                throw new ModelActionException("Made by a graph, so a direct change would be overwritten by the next solution: " + string.Join("; ", locked.Take(10))
                    + (locked.Count > 10 ? $" and {locked.Count - 10} more" : "")
                    + ". Change them in the graph (graph_patch), or the user releases them at the node (right click > Release objects).");

            var deleted = new HashSet<string>(plan.Ops.Where(o => o.Kind == ModelOpKind.Delete).SelectMany(o => o.Ids), StringComparer.OrdinalIgnoreCase);
            if (plan.Ops.Any(o => o.Kind != ModelOpKind.Delete && o.Ids.Any(deleted.Contains)))
                throw new ModelActionException("A part is both changed and deleted.");
            plan.Deletes = deleted.Count;

            foreach (var kv in parts)
            {
                var json = kv.Value.ToJson();
                plan.Before.Add(json);
                plan.Revisions[kv.Key] = Hash(json.ToJsonString());
            }

            foreach (var op in plan.Ops)
            {
                if (op.Creates) { plan.Lines.Add(CreateLine(op)); continue; }
                foreach (var id in op.Ids)
                {
                    var p = parts[id];
                    if (op.Kind == ModelOpKind.Delete) plan.Lines.Add("delete " + p.Label);
                    else if (op.Kind == ModelOpKind.SetProperty)
                        plan.Lines.Add($"{p.Label}: {op.Property} {Show(p.Properties != null && p.Properties.TryGetValue(op.Property, out var old) ? old : null)} → {Show(op.Value)}");
                    else
                    {
                        if ((op.Profile != null || op.Material != null) && !p.CanChangeSection)
                            throw new ModelActionException($"{p.Label}: {p.SectionNote ?? "profile and material cannot be changed"}.");
                        if (host.HasClasses && p.Type == "bolts") throw new ModelActionException($"{p.Label}: bolt groups have no name or class.");
                        var changes = new List<string>();
                        if (op.Profile != null) changes.Add($"profile {Show(p.Profile)} → {op.Profile}");
                        if (op.Material != null) changes.Add($"material {Show(p.Material)} → {op.Material}");
                        if (op.Name != null) changes.Add($"name {Show(p.Name)} → {op.Name}");
                        if (op.Class != null) changes.Add($"class {Show(p.Class)} → {op.Class}");
                        plan.Lines.Add(p.Label + ": " + string.Join(", ", changes));
                    }
                }
            }
            // one line per change: a line break in a name must not fake or hide another line in the confirmation
            plan.Lines = plan.Lines.Select(OneLine).ToList();
            return plan;
        }

        private static string OneLine(string text) => System.Text.RegularExpressions.Regex.Replace(text ?? "", @"[\s\p{C}]+", " ");

        private static string CreateLine(ModelOp op)
        {
            if (op.Kind == ModelOpKind.CreatePlate)
                return $"create plate {op.Thickness.ToString("0.###", CultureInfo.InvariantCulture)} mm, {op.Outline.Count} corners from {Point(op.Outline[0])}" + (op.Material != null ? ", " + op.Material : "");
            return $"create {(op.Kind == ModelOpKind.CreateColumn ? "column" : "beam")} {op.Profile} {Point(op.Start)} – {Point(op.End)}" + (op.Material != null ? ", " + op.Material : "");
        }

        private static ModelOp ParseOp(JsonNode node, int index, IModelAccess host)
        {
            Exception Bad(string why) => new ModelActionException($"Op {index + 1}: {why}");
            var o = node as JsonObject ?? throw Bad("not an object.");
            var name = Str(o, "op");
            var op = new ModelOp
            {
                Profile = Str(o, "profile"), Material = Str(o, "material"), Class = Str(o, "class"),
            };
            string[] allowed;
            switch (name)
            {
                case "set": op.Kind = ModelOpKind.Set; op.Name = Str(o, "name"); allowed = new[] { "id", "ids", "profile", "material", "name", "class" }; break;
                case "set_property": op.Kind = ModelOpKind.SetProperty; op.Property = Str(o, "name"); allowed = new[] { "id", "ids", "name", "value" }; break;
                case "create_beam": op.Kind = ModelOpKind.CreateBeam; op.Name = Str(o, "name"); allowed = new[] { "start", "end", "profile", "material", "name", "class" }; break;
                case "create_column": op.Kind = ModelOpKind.CreateColumn; op.Name = Str(o, "name"); allowed = new[] { "start", "end", "profile", "material", "name", "class" }; break;
                case "create_plate": op.Kind = ModelOpKind.CreatePlate; op.Name = Str(o, "name"); allowed = new[] { "outline", "thickness", "material", "name", "class" }; break;
                case "delete": op.Kind = ModelOpKind.Delete; allowed = new[] { "id", "ids" }; break;
                default: throw Bad("\"op\" is set, set_property, create_beam, create_column, create_plate or delete.");
            }
            var unknown = o.Select(k => k.Key).Where(k => k != "op" && !allowed.Contains(k)).ToList();
            if (unknown.Count > 0) throw Bad($"{name} does not take {string.Join(", ", unknown)} (allowed: {string.Join(", ", allowed)}).");
            if (op.Class != null && !host.HasClasses) throw Bad($"{host.HostName} parts have no class.");

            if (op.Creates)
            {
                if (op.Kind == ModelOpKind.CreatePlate)
                {
                    var pts = o["outline"] as JsonArray;
                    if (pts == null || pts.Count < 3) throw Bad("\"outline\" needs at least three points [x,y,z].");
                    op.Outline = pts.Select(p => Point(p) ?? throw Bad("outline points are [x,y,z] in mm.")).ToList();
                    op.Thickness = Number(o["thickness"]) ?? throw Bad("\"thickness\" (mm) is required.");
                    if (op.Thickness <= 0) throw Bad("\"thickness\" must be positive.");
                }
                else
                {
                    op.Start = Point(o["start"]) ?? throw Bad("\"start\" [x,y,z] in mm is required.");
                    op.End = Point(o["end"]) ?? throw Bad("\"end\" [x,y,z] in mm is required.");
                    if (op.Start.Zip(op.End, (a, b) => Math.Abs(a - b)).All(d => d < 0.01)) throw Bad("start and end are the same point.");
                    if (string.IsNullOrWhiteSpace(op.Profile)) throw Bad("\"profile\" is required.");
                }
                return op;
            }

            op.Ids = Ids(o["ids"] ?? o["id"]);
            if (op.Ids.Count == 0) throw Bad("\"ids\" is required.");
            if (op.Kind == ModelOpKind.Set && op.Profile == null && op.Material == null && op.Name == null && op.Class == null)
                throw Bad("set needs profile, material, name or class.");
            if (op.Kind == ModelOpKind.SetProperty)
            {
                if (string.IsNullOrWhiteSpace(op.Property)) throw Bad("\"name\" of the attribute is required.");
                if (op.Property.StartsWith("PRMTRS", StringComparison.OrdinalIgnoreCase) || op.Property.StartsWith("Parametrus", StringComparison.OrdinalIgnoreCase))
                    throw Bad("this attribute is used by Parametrus itself.");
                if (!(o["value"] is JsonValue v)) throw Bad("\"value\" (text, number or true/false) is required.");
                if (v.TryGetValue<bool>(out var b)) op.Value = b;
                else if (v.TryGetValue<string>(out var s)) op.Value = s;
                else op.Value = Number(v) ?? throw Bad("\"value\" must be text, a number or true/false.");
            }
            return op;
        }

        // ------------------------------------------------------------------ helpers

        private static string Show(object v) => v == null || (v as string) == "" ? "(none)" : Convert.ToString(v, CultureInfo.InvariantCulture);

        private static string Point(double[] p) => "(" + string.Join(", ", p.Select(v => v.ToString("0.#", CultureInfo.InvariantCulture))) + ")";

        private static double[] Point(JsonNode n)
        {
            if (!(n is JsonArray a) || a.Count != 3) return null;
            var p = a.Select(Number).ToArray();
            return p.Any(v => v == null) ? null : p.Select(v => v.Value).ToArray();
        }

        /// <summary>A finite number from parsed or constructed JSON, else null.</summary>
        private static double? Number(JsonNode n)
        {
            if (!(n is JsonValue v)) return null;
            double d;
            if (v.TryGetValue<double>(out var x)) d = x;
            else if (v.TryGetValue<int>(out var i)) d = i;
            else if (v.TryGetValue<long>(out var l)) d = l;
            else return null;
            return double.IsNaN(d) || double.IsInfinity(d) ? (double?)null : d;
        }

        private static string Str(JsonObject o, string key) => o[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;

        private static int Int(JsonObject o, string key, int fallback) => (int?)Number(o[key]) ?? fallback;

        private static List<string> Ids(JsonNode n)
        {
            var list = new List<string>();
            if (n is JsonArray a) foreach (var x in a) { if (x is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) list.Add(s); }
            else if (n is JsonValue one && one.TryGetValue<string>(out var single) && single.Length > 0) list.Add(single);
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
    }
}
