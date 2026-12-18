using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>Только чтение: открытые коннекторы, кандидаты на соединение и распределение зазоров.</summary>
    internal static class PipeConnectionDiagnostics
    {
        private static readonly double[] BinEdges = { 10, 50, 150, 300, 1000 };
        private static readonly string[] BinNames = { "0-10", "10-50", "50-150", "150-300", "300-1000", ">1000" };

        private static int Bin(double gapMm)
        {
            for (int i = 0; i < BinEdges.Length; i++) if (gapMm < BinEdges[i]) return i;
            return BinEdges.Length;
        }

        private sealed class Item
        {
            public long Id;
            public string Kind;
            public string Class;
            public long Candidate;
            public double Gap, Lateral, Height, Angle;
            public bool? SameSystem;
        }

        internal static Dictionary<string, object> Run(Document doc, PipeNetworkScope scope, double searchMm, int maxItems,
            double stubMaxMm, double levelToleranceMm, OperationBudget budget, double heightMaxMm = 1500, double planGapMm = 300, double mainMinDnMm = 80,
            BranchSizingTable sizing = null)
        {
            var openByOwner = new Dictionary<string, int>();
            void Count(string key, int n) { if (n == 0) return; openByOwner.TryGetValue(key, out int v); openByOwner[key] = v + n; }

            int remaining = scope.Uncollected + scope.Pipes.Count(x => x.Editable) + scope.OtherOwners.Count +
                scope.Sprinklers.Count + scope.Equipment.Count;
            foreach (var owner in scope.OtherOwners)
            {
                if (budget.Expired) break;
                Count(owner.Category?.Name ?? "other", EndConnectors(owner).Count(c => !c.IsConnected));
                remaining--;
            }

            var items = new List<Item>();
            // Свободные патрубки деталей, которые смотрят на встречный патрубок или конец трубы.
            var portGaps = PipeConnectionPlanner.FittingGaps(doc, scope, planGapMm, heightMaxMm, budget);
            var gapByEnd = portGaps.Where(x => x.To.PipeEnd != null).GroupBy(x => x.To.PipeEnd.Key).ToDictionary(g => g.Key, g => g.First());
            foreach (PortGap gap in portGaps)
                items.Add(new Item
                {
                    Id = gap.From.Id, Kind = "fitting_port", Class = gap.Problem == null ? "fitting_gap" : "fitting_gap_" + gap.Problem,
                    Candidate = gap.To.Id, Gap = gap.GapMm, SameSystem = gap.Problem != "other_system",
                });
            var sizingSeeds = new List<PipeInfo>();
            var cappedStubs = new List<PipeInfo>();
            foreach (PipeInfo pipe in scope.Pipes.Where(x => x.Editable).OrderBy(x => x.Id))
            {
                if (budget.Expired) break;
                Count("pipes", pipe.Ends.Count(e => e.Open));
                if (pipe.Length <= FromMm(stubMaxMm) && pipe.Ends.Any((e) => PipeNetworkScope.CapAt(pipe, e.Index) != null))
                    cappedStubs.Add(pipe);
                if (!pipe.Fire) { remaining--; continue; }
                bool? fed = null;
                foreach (PipeEnd end in pipe.Ends)
                {
                    if (budget.Expired) break;
                    var matches = end.Open
                        ? PipeConnectionPlanner.Matches(end, scope.Near(end.Origin, FromMm(searchMm)), searchMm, searchMm, searchMm, levelToleranceMm)
                        : new List<EndMatch>();
                    if (budget.Expired) break;
                    EndMatch best = matches.FirstOrDefault(m => m.SameSystem) ?? matches.FirstOrDefault();
                    if (best == null || !best.SameSystem)
                    {
                        // Ветка над или под магистралью большего диаметра: отвод, вертикаль, врезка.
                        var risers = PipeConnectionPlanner.RiserMatches(end, scope.Near(end.Origin, FromMm(planGapMm) + 2), planGapMm, levelToleranceMm, heightMaxMm);
                        if (budget.Expired) break;
                        if (risers.Count != 0 && (end.Open || PipeNetworkScope.CapAt(pipe, end.Index) != null))
                        {
                            if (fed == null) fed = PipeConnectionPlanner.FedFromLarger(pipe, budget: budget);
                            if (budget.Expired) break;
                            if (fed == false)
                            {
                                RiserMatch r = risers[0];
                                items.Add(new Item
                                {
                                    Id = pipe.Id, Kind = "pipe_end_" + end.Index + (end.Open ? "" : "_capped"), Class = "branch_to_main",
                                    Candidate = r.Main.Id, Gap = Math.Abs(r.PlanMm), Height = r.RiseMm, SameSystem = true,
                                });
                                continue;
                            }
                        }
                    }
                    if (!end.Open) continue;
                    // Конец трубы смотрит на патрубок детали: он уже учтён парой fitting_gap.
                    if (best == null && gapByEnd.ContainsKey(end.Key)) continue;
                    items.Add(new Item
                    {
                        Id = pipe.Id,
                        Kind = "pipe_end_" + end.Index,
                        Class = best?.Class ?? "none",
                        Candidate = best?.Target.Id ?? 0,
                        Gap = best?.GapMm ?? 0,
                        Lateral = best?.LateralMm ?? 0,
                        Height = best?.SkewMm ?? 0,
                        Angle = best?.AngleDeg ?? 0,
                        SameSystem = best?.SameSystem,
                    });
                }
                if (budget.Expired) break;
                remaining--;
                if (sizing != null && Math.Abs(pipe.Dir.Z) < 0.05 && !PipeConnectionPlanner.IsMainDn(pipe, mainMinDnMm))
                    sizingSeeds.Add(pipe);
            }

            int unconnected = 0, withoutSystem = 0;
            var unconnectedIds = new List<long>();
            var onMain = new List<long>();
            foreach (FamilyInstance spr in scope.Sprinklers.OrderBy(x => RevitIds.IdOf(x.Id)))
            {
                if (budget.Expired) break;
                var connectors = EndConnectors(spr);
                Count("sprinklers", connectors.Count(c => !c.IsConnected));
                Connector conn = connectors.FirstOrDefault(c => !c.IsConnected);
                if (conn == null)
                {
                    if (FeedsFromMain(spr, mainMinDnMm, budget)) onMain.Add(RevitIds.IdOf(spr.Id));
                    if (!budget.Expired) remaining--;
                    continue;
                }
                unconnected++;
                unconnectedIds.Add(RevitIds.IdOf(spr.Id));
                if (PipeNetworkScope.SystemOfSprinkler(spr) == null) withoutSystem++;
                var item = SprinklerItem(scope, spr, conn, searchMm, stubMaxMm);
                if (budget.Expired) break;
                items.Add(item);
                remaining--;
            }

            var classes = items.GroupBy(x => x.Class).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => (object)new Dictionary<string, object>
            {
                ["count"] = g.Count(),
                ["ids"] = g.Select(x => x.Id).Distinct().Take(maxItems).ToList(),
                ["gapHistogramMm"] = Histogram(g.Where(x => x.Class != "none").Select(x => x.Gap)),
            });
            var all = Histogram(items.Where(x => x.Class != "none").Select(x => x.Gap));
            int total = items.Count, none = items.Count(x => x.Class == "none");

            // Звенья цепочки «элемент → отвод → магистраль».
            object Group(IEnumerable<long> ids)
            {
                var list = ids.Distinct().ToList();
                return new Dictionary<string, object> { ["count"] = list.Count, ["ids"] = list.Take(maxItems).ToList() };
            }
            var mainOpenEnds = scope.Pipes.Where(x => x.Editable && x.Fire && PipeConnectionPlanner.IsMainDn(x, mainMinDnMm) && x.Ends.Any(e => e.Open))
                .Select(x => x.Id);
            var equipment = new List<long>();
            foreach (var device in scope.Equipment)
            {
                if (budget.Expired) break;
                if (EndConnectors(device).Any(c => !c.IsConnected && IsFireConnector(c))) equipment.Add(RevitIds.IdOf(device.Id));
                remaining--;
            }
            var chain = new Dictionary<string, object>
            {
                ["mainMinDnMm"] = mainMinDnMm,
                ["elementsWithoutBranch"] = Group(unconnectedIds),
                ["branchesWithoutMain"] = Group(items.Where(x => x.Class == "branch_to_main").Select(x => x.Id)),
                ["mainOpenEnds"] = Group(mainOpenEnds),
                ["sprinklersOnMain"] = Group(onMain),
                ["equipmentUnconnected"] = Group(equipment),
                ["branchSizing"] = SizingCheck(sizingSeeds, sizing, mainMinDnMm, maxItems, budget, ref remaining),
            };

            var result = new Dictionary<string, object>
            {
                ["view"] = scope.View.Name,
                ["selection"] = scope.HasSelection,
                ["scope"] = new Dictionary<string, object>
                {
                    ["pipes"] = scope.Pipes.Count,
                    ["editablePipes"] = scope.Pipes.Count(x => x.Editable),
                    ["firePipes"] = scope.Pipes.Count(x => x.Fire),
                    ["sprinklers"] = scope.Sprinklers.Count,
                    ["skippedOtherLevel"] = scope.SkippedOtherLevel,
                    ["skippedNotStraight"] = scope.SkippedNotPipeLine,
                },
                ["openConnectors"] = openByOwner,
                ["openConnectorsTotal"] = openByOwner.Values.Sum(),
                ["unconnectedSprinklers"] = unconnected,
                ["sprinklersWithoutSystem"] = withoutSystem,
                ["cappedStubs"] = new Dictionary<string, object>
                {
                    ["maxLengthMm"] = stubMaxMm,
                    ["count"] = cappedStubs.Count,
                    ["ids"] = cappedStubs.Select(x => x.Id).Take(maxItems).ToList(),
                },
                ["chain"] = chain,
                ["classes"] = classes,
                ["gapHistogramMm"] = all,
                ["classifiedEnds"] = total,
                ["classNone"] = none,
                ["items"] = items.Take(maxItems).Select(x => new Dictionary<string, object>
                {
                    ["id"] = x.Id, ["kind"] = x.Kind, ["class"] = x.Class, ["candidate"] = x.Candidate == 0 ? null : (object)x.Candidate,
                    ["gapMm"] = Math.Round(x.Gap, 1, MidpointRounding.AwayFromZero), ["lateralMm"] = Math.Round(x.Lateral, 1, MidpointRounding.AwayFromZero), ["heightMm"] = Math.Round(x.Height, 1, MidpointRounding.AwayFromZero),
                    ["angleDegrees"] = Math.Round(x.Angle, 1, MidpointRounding.AwayFromZero), ["sameSystem"] = x.SameSystem,
                }).ToList(),
                ["truncated"] = items.Count > maxItems,
                ["summary"] = $"Открытых коннекторов: {openByOwner.Values.Sum()}, неподключённых сплинклеров: {unconnected} (без системы {withoutSystem}), " +
                    $"концов без кандидата: {none} из {total}.",
            };
            result["timedOut"] = budget.Expired;
            result["remaining"] = remaining;
            if (budget.Expired) result["summary"] += $" Проверка неполная. Осталось элементов {remaining}.";
            return result;
        }

        /// <summary>Проверяет все трубы одной ветки по общему числу оросителей и общей длине.</summary>
        private static Dictionary<string, object> SizingCheck(List<PipeInfo> seeds, BranchSizingTable table, double mainMinDnMm, int maxItems,
            OperationBudget budget, ref int remaining)
        {
            if (table == null)
                return new Dictionary<string, object>
                {
                    ["stored"] = false,
                    ["message"] = "Таблица Ду отводов в проекте не задана (set_branch_sizing). Проверка Ду пропущена.",
                };

            var visited = new HashSet<long>();
            var mismatches = new List<Dictionary<string, object>>();
            var uncovered = new List<long>();
            var unresolved = new List<object>();
            int checkedCount = 0;
            foreach (PipeInfo seed in seeds)
            {
                if (budget.Expired) break;
                if (visited.Contains(seed.Id)) continue;
                BranchWalkResult branch = PipeBranchWalker.Walk(seed.Pipe, mainMinDnMm, budget);
                if (budget.Expired) break;
                visited.Add(seed.Id);
                visited.UnionWith(branch.NetworkPipeIds);
                if (!branch.IsDefined)
                {
                    unresolved.Add(new { id = seed.Id, reason = branch.FailureReason, mains = branch.MainIds.OrderBy(x => x).ToList() });
                    continue;
                }

                checkedCount += branch.PipeIds.Count;
                if (branch.SprinklerIds.Count == 0) continue;
                BranchSizingRow row = table.Find(branch.SprinklerIds.Count, branch.LengthMm);
                if (row == null)
                {
                    uncovered.AddRange(branch.PipeIds.OrderBy(id => id));
                    continue;
                }

                foreach (long id in branch.PipeIds.OrderBy(x => x))
                {
                    if (budget.Expired) { visited.ExceptWith(branch.NetworkPipeIds); visited.Remove(seed.Id); break; }
                    var pipe = seed.Pipe.Document.GetElement(RevitIds.ToElementId(id)) as MEPCurve;
                    if (pipe == null) continue;
                    double dn = ToMm(pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0);
                    if (Math.Abs(row.DnMm - dn) <= 0.5) continue;
                    mismatches.Add(new Dictionary<string, object>
                    {
                        ["id"] = id,
                        ["dnMm"] = Math.Round(dn, 1, MidpointRounding.AwayFromZero),
                        ["requiredDnMm"] = row.DnMm,
                        ["gost"] = row.Gost,
                        ["sprinklers"] = branch.SprinklerIds.Count,
                        ["branchLengthMm"] = Math.Round(branch.LengthMm, MidpointRounding.AwayFromZero),
                        ["larger"] = dn > row.DnMm + 0.5,
                    });
                }
            }

            if (budget.Expired) remaining += seeds.Count(x => !visited.Contains(x.Id));
            return new Dictionary<string, object>
            {
                ["stored"] = true,
                ["revision"] = table.Revision,
                ["checked"] = checkedCount,
                ["notResolved"] = unresolved.Count,
                ["warnings"] = unresolved.Take(maxItems).ToList(),
                ["mismatchCount"] = mismatches.Count,
                ["mismatches"] = mismatches.Take(maxItems).ToList(),
                ["notInTable"] = new Dictionary<string, object> { ["count"] = uncovered.Count, ["ids"] = uncovered.Take(maxItems).ToList() },
            };
        }

        private static bool IsFireConnector(Connector c)
        {
            if (c.Domain != Domain.DomainPiping) return false;
            try
            {
                PipeSystemType t = c.PipeSystemType;
                return t == PipeSystemType.FireProtectWet || t == PipeSystemType.FireProtectDry ||
                    t == PipeSystemType.FireProtectPreaction || t == PipeSystemType.FireProtectOther;
            }
            catch (Exception ex) { PluginLog.Warn("diagnose_pipe_connections.equipment", ex.Message); return false; }
        }

        /// <summary>
        /// Сплинклер врезан прямо в магистраль: идём от него по сети, пока не встретим трубу крупнее опуска.
        /// За тройником и врезкой дальше не идём: это уже точка подключения к отводу или магистрали.
        /// </summary>
        private static bool FeedsFromMain(FamilyInstance spr, double mainMinDnMm, OperationBudget budget)
        {
            var seen = new HashSet<long> { RevitIds.IdOf(spr.Id) };
            var queue = new Queue<Element>();
            queue.Enqueue(spr);
            double firstDn = 0;
            int steps = 0;
            while (!budget.Expired && queue.Count > 0 && steps++ < 30)
            {
                Element element = queue.Dequeue();
                var refs = PhysicalRefs(ManagerOf(element)).ToList();
                bool junction = !(element is MEPCurve) && EndConnectors(element).Count >= 3;
                foreach (var pair in refs)
                {
                    Element other = pair.Remote.Owner;
                    if (other == null || !seen.Add(RevitIds.IdOf(other.Id))) continue;
                    bool terminal = junction || pair.Remote.ConnectorType == ConnectorType.Curve;
                    if (other is MEPCurve pipe && IsPipe(other))
                    {
                        double dn = ToMm(pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0);
                        if (dn > mainMinDnMm + 0.5) return true;
                        if (firstDn == 0) firstDn = dn;
                        else if (dn > firstDn + 0.5) continue;
                    }
                    if (!terminal) queue.Enqueue(other);
                }
            }
            return false;
        }

        private static Dictionary<string, object> Histogram(IEnumerable<double> gaps)
        {
            var counts = new int[BinNames.Length];
            foreach (double gap in gaps) counts[Bin(gap)]++;
            var result = new Dictionary<string, object>();
            for (int i = 0; i < counts.Length; i++) result[BinNames[i]] = counts[i];
            return result;
        }

        private static Item SprinklerItem(PipeNetworkScope scope, FamilyInstance spr, Connector conn, double searchMm, double stubMaxMm)
        {
            var item = new Item { Id = RevitIds.IdOf(spr.Id), Kind = "sprinkler", Class = "none" };
            XYZ s = conn.Origin, d = conn.CoordinateSystem.BasisZ.Normalize();
            PipeEnd touching = PipeConnectionPlanner.TouchingEnd(scope, s, d, null, null);
            if (touching != null)
            {
                item.Class = "sprinkler_touching_pipe";
                item.Candidate = touching.Pipe.Id;
                item.Gap = ToMm(touching.Origin.DistanceTo(s));
                return item;
            }
            double bestStub = double.MaxValue;
            foreach (PipeInfo q in scope.Near(s, FromMm(searchMm)))
            {
                if (!q.Fire || q.Length > FromMm(stubMaxMm)) continue;
                for (int i = 0; i < 2; i++)
                {
                    if (q.Ends[i].Open) continue;
                    double distance = ToMm((s - q.Ends[i].Origin).GetLength());
                    // Дешёвая проверка расстояния раньше обхода коннекторов Revit.
                    if (distance <= searchMm && distance < bestStub && PipeNetworkScope.CapAt(q, i) != null)
                    {
                        bestStub = distance;
                        item.Class = "sprinkler_capped_stub";
                        item.Candidate = q.Id;
                        item.Gap = distance;
                        item.Lateral = ToMm(Horizontal(s - q.Ends[i].Origin).GetLength());
                        item.Height = ToMm(Math.Abs((s - q.Ends[i].Origin).Z));
                    }
                }
            }
            if (item.Class != "none") return item;

            double bestH = double.MaxValue;
            foreach (PipeInfo q in scope.Near(s, FromMm(searchMm)))
            {
                if (!q.Fire || q.Length < FromMm(stubMaxMm) || Math.Abs(q.Dir.Z) > 0.5) continue;
                XYZ a = Horizontal(q.A), ab = Horizontal(q.B) - a;
                double l2 = ab.DotProduct(ab);
                if (l2 < 1e-12) continue;
                double t = Math.Max(0, Math.Min(1, (Horizontal(s) - a).DotProduct(ab) / l2));
                XYZ foot = q.A + (q.B - q.A) * t;
                double h = ToMm(Horizontal(s - foot).GetLength());
                double rise = (foot - s).DotProduct(d);
                if (h > searchMm || rise <= 0 || h >= bestH) continue;
                bestH = h;
                item.Class = "sprinkler_below_pipe";
                item.Candidate = q.Id;
                item.Gap = h;
                item.Lateral = h;
                item.Height = ToMm(rise);
                item.SameSystem = true;
                MEPSystem system = PipeNetworkScope.SystemOfSprinkler(spr);
                if (system != null) item.SameSystem = SameSystem(system.GetTypeId(),
                    system.get_Parameter(BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM)?.AsString()?.Trim(), q.SystemType, q.Abbreviation);
            }
            return item;
        }
    }
}
