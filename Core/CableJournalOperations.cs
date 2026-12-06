using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ARBM.CableJournalExporter.Models;
using ARBM.CableJournalExporter.Revit;
using ARBM.CableJournalExporter.Services;
using ARBM.CableJournalExporter.Systems.Souye;
using ARBM.CableJournalExporter.Systems.Souye.Models;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core.CableJournal;
using PluginForRevit2022.Mcp;

namespace PluginForRevit2022.Core
{
    internal sealed class CableJournalRequest
    {
        /// <summary>security, aps или souye.</summary>
        public string System { get; set; }
        /// <summary>Значение параметра «Комментарии», по которому отбираются элементы.</summary>
        public string Comments { get; set; }
        public long? ControllerElementId { get; set; }
        public string ApsLineKey { get; set; }
        public bool PreviewConnectionOrder { get; set; }
        public List<string> ConnectionOrder { get; set; }
        public bool AcceptFallbackLengths { get; set; }
        /// <summary>СОУЭ: eom или adsk.</summary>
        public string ParameterStandard { get; set; }
        public string Form { get; set; }
        public string TemplatePath { get; set; }
        public string SavePath { get; set; }
        public bool Overwrite { get; set; }
        public bool DryRun { get; set; } = true;
    }

    /// <summary>
    /// MCP-версия команд кабельного журнала: без окон, все данные приходят параметрами.
    /// Расчёт тот же, что у команд на ленте.
    /// </summary>
    internal static class CableJournalOperations
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

        public static Dictionary<string, object> Export(Document doc, CableJournalRequest request)
        {
            string system = (request.System ?? "").Trim().ToLowerInvariant();
            if (system != "security" && system != "aps" && system != "souye")
            {
                throw new ArgumentException("system: security, aps или souye.");
            }
            if (string.IsNullOrWhiteSpace(request.ApsLineKey)) request.ApsLineKey = null;
            if (request.ApsLineKey != null)
            {
                if (system != "aps") throw new ArgumentException("apsLineKey используется только для АПС.");
                var parts = request.ApsLineKey.Split(new[] { '|' }, 5);
                if (parts.Length != 5 || !string.Equals(parts[0], "aps", StringComparison.OrdinalIgnoreCase) ||
                    !int.TryParse(parts[2], out _) || !int.TryParse(parts[3], out _) || string.IsNullOrWhiteSpace(parts[4]))
                    throw new ArgumentException("apsLineKey: используйте ключ линии АПС из list_marked_lines.");
                if (!string.IsNullOrWhiteSpace(request.Comments) &&
                    !string.Equals(request.Comments.Trim(), parts[4].Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("comments не совпадает с комментарием в apsLineKey.");
                request.Comments = parts[4].Trim();
                request.ApsLineKey = DeviceLineOperations.ApsKey(parts[1], parts[2], parts[3], request.Comments);
                if (request.PreviewConnectionOrder)
                {
                    if (!request.DryRun || request.ConnectionOrder?.Count > 0)
                        throw new ArgumentException("Для предложения порядка оставьте dryRun=true и не передавайте connectionOrder.");
                    return PreviewApsConnection(doc, request);
                }
                if (request.ConnectionOrder?.Count == 0)
                    throw new ArgumentException("Пустой connectionOrder. Не передавайте его для сохранённого режима или передайте все UID шлейфа.");
            }
            else if (request.PreviewConnectionOrder || request.ConnectionOrder != null)
            {
                throw new ArgumentException("Для работы с порядком подключения укажите apsLineKey.");
            }
            if (request.AcceptFallbackLengths && system != "aps")
                throw new ArgumentException("acceptFallbackLengths используется только для КЖ АПС.");
            if (system != "security" && string.IsNullOrWhiteSpace(request.Comments) && !(system == "souye" && request.ControllerElementId.HasValue))
            {
                throw new ArgumentException("Укажите comments — значение параметра «Комментарии» (например, АПС).");
            }
            string formName = (request.Form ?? "aerbim").Trim().ToLowerInvariant();
            if (formName != "aerbim" && formName != "a3")
                throw new ArgumentException("form: aerbim или a3.");
            var form = formName == "a3" ? CableJournalForm.A3 : CableJournalForm.AerBim;
            var exporter = new JournalFormExporter(form);
            if (form == CableJournalForm.A3)
            {
                var validation = exporter.Validate(JournalFormExporter.BuiltInA3, new TemplateStructure());
                if (!validation.IsValid) throw new ArgumentException(validation.Message);
            }
            else if (!string.IsNullOrWhiteSpace(request.TemplatePath))
            {
                ValidateTemplate(request.TemplatePath);
            }
            else if (!request.DryRun)
            {
                throw new ArgumentException("Укажите templatePath — файл шаблона Excel.");
            }
            if (!request.DryRun)
            {
                CheckSavePath(request);
            }

            var timer = Stopwatch.StartNew();
            var messages = new List<string>();
            List<CableRecord> records = Calculate(doc, request, messages, out int connectionFallbackLengths, out SouyeBuildResult souyeResult);

            bool connectionSaved = false;
            if (!request.DryRun)
            {
                bool saveOrder = request.ApsLineKey != null && request.ConnectionOrder?.Count > 0;
                if (connectionFallbackLengths > 0 && !request.AcceptFallbackLengths)
                    throw new InvalidOperationException($"В шлейфах по подключению длин, рассчитанных с обходом разрыва или по прямой: {connectionFallbackLengths}. " +
                        "Проверьте connectionFallbackLengths в dryRun и подтвердите выгрузку через acceptFallbackLengths=true.");
                if (!saveOrder)
                    exporter.ExportCableRecords(request.TemplatePath, request.SavePath, records, souyeResult?.LoopSummaries, open: false, overwrite: request.Overwrite);
                else
                {
                    using (var group = new TransactionGroup(doc, "AerBIM: подтвердить порядок и выгрузить КЖ"))
                    {
                        if (group.Start() != TransactionStatus.Started)
                            throw new InvalidOperationException("Не удалось начать сохранение порядка подключения.");
                        DeviceLineOperations.SaveConnectionOrder(doc, request.ApsLineKey, request.ConnectionOrder);
                        exporter.ExportCableRecords(request.TemplatePath, request.SavePath, records, null, open: false, overwrite: request.Overwrite);
                        connectionSaved = group.Assimilate() == TransactionStatus.Committed;
                        if (!connectionSaved) messages.Add("Журнал выгружен. Revit не сохранил порядок подключения в модели.");
                    }
                }
            }

            var result = new Dictionary<string, object>
            {
                ["dryRun"] = request.DryRun,
                ["system"] = system,
                ["form"] = formName,
                ["records"] = records.Count,
                ["fallbackLengths"] = records.Count(r => r.IsFallbackForLength),
                ["connectionFallbackLengths"] = connectionFallbackLengths,
                ["sample"] = records.Take(20).Select(Row).ToList(),
                ["messages"] = messages.Distinct().Take(100).ToList(),
                ["savedTo"] = request.DryRun ? null : request.SavePath,
                ["apsLineKey"] = request.ApsLineKey,
                ["connectionOrderSaved"] = connectionSaved,
                ["log"] = ExecutionLogger.GetLogPath(),
                ["elapsedMs"] = timer.ElapsedMilliseconds,
                ["summary"] = request.DryRun
                    ? $"Предпросмотр: строк журнала: {records.Count}. Для записи файла повторите с dryRun=false."
                    : $"Журнал сохранён: {request.SavePath}, строк: {records.Count}.",
            };
            if (souyeResult != null)
            {
                result["loopSummaries"] = souyeResult.LoopSummaries.Select(LoopSummary).ToList();
                result["sectionWarnings"] = souyeResult.SectionWarnings.ToList();
                result["tunnelFailures"] = souyeResult.TunnelFailures.Select(RouteFailureFields).ToList();
                result["unconfirmedLengths"] = records.Count(r => r.RouteStatus == CableRouteStatus.Unconfirmed);
            }
            return result;
        }

        internal static List<CableRecord> Calculate(Document doc, CableJournalRequest request, List<string> messages) =>
            Calculate(doc, request, messages, out _, out _);

        private static List<CableRecord> Calculate(Document doc, CableJournalRequest request, List<string> messages,
            out int connectionFallbackLengths, out SouyeBuildResult souyeResult)
        {
            string system = (request.System ?? "").Trim().ToLowerInvariant();
            if (system != "aps" && system != "security" && system != "souye") throw new ArgumentException("system: aps, security, souye.");
            if (system != "security" && string.IsNullOrWhiteSpace(request.Comments) && !(system == "souye" && request.ControllerElementId.HasValue)) throw new ArgumentException("Укажите comments.");
            List<CableRecord> records;
            using (JournalDialog.Capture(messages))
            using (var cancel = new TimeoutCancel())
            {
                records = Build(doc, system, request, cancel.Monitor, messages, out connectionFallbackLengths, out souyeResult);
            }

            if (records == null || records.Count == 0)
            {
                throw new InvalidOperationException("Кабельный журнал не сформирован." +
                    (messages.Count > 0 ? " " + string.Join(" | ", messages.Distinct().Take(10)) : " Нет подходящих элементов."));
            }

            MarkingSettings.ApplyLineReserve(records);

            return records;
        }

        private static List<CableRecord> Build(Document doc, string system, CableJournalRequest request,
                                               CancellationMonitor cancel, List<string> messages, out int connectionFallbackLengths,
                                               out SouyeBuildResult souyeResult)
        {
            connectionFallbackLengths = 0;
            souyeResult = null;
            string comments = request.Comments?.Trim();
            switch (system)
            {
                case "aps":
                {
                    var parser = new ApsElementParser();
                    List<ApsControllerWithLoops> controllers;
                    if (request.ApsLineKey == null)
                    {
                        controllers = new ApsDataCollector(parser).CollectApsControllersWithLoopsByParam(doc, comments, cancel);
                        var stored = LineConnectionOrder.Read(doc);
                        var members = LineConnectionOrder.Members(doc, LineConnectionOrder.KeysWithComment(stored.Keys, comments));
                        messages.InsertRange(0, LineConnectionOrder.EmptyWarnings(stored, members));
                        if (controllers == null || controllers.Count == 0) return null;
                        var connected = (from controller in controllers
                                         from loop in controller.Loops
                                         let key = LineConnectionOrder.ApsKey(loop)
                                         where key != null && stored.ContainsKey(key)
                                         select (Key: key, Loop: loop)).ToList();
                        var duplicate = connected.GroupBy(item => item.Key).FirstOrDefault(group => group.Count() > 1);
                        if (duplicate != null)
                            throw new InvalidOperationException($"Найдено несколько приборов для шлейфа «{duplicate.Key}».");
                        var keys = new HashSet<string>(connected.Select(item => item.Key), StringComparer.OrdinalIgnoreCase);
                        string omitted = members.Keys.FirstOrDefault(key => !keys.Contains(key) && members[key].Count > 0);
                        if (omitted != null)
                            throw new InvalidOperationException($"Размеченный шлейф по подключению «{omitted}» не прошёл проверку КЖ. " +
                                string.Join(" | ", messages.Distinct().Take(10)));
                        foreach (var item in connected)
                        {
                            LineConnectionOrder.RequireMembers(item.Loop, members[item.Key]);
                            ApplySavedApsOrder(item.Key, item.Loop, members[item.Key], stored[item.Key]);
                        }
                    }
                    else
                    {
                        var (controller, loop, devices) = ApsConnection(doc, request, parser, cancel, messages);
                        if (request.ConnectionOrder != null)
                            LineConnectionOrder.Apply(loop, request.ConnectionOrder);
                        else if (LineConnectionOrder.Read(doc).TryGetValue(request.ApsLineKey, out var saved))
                            ApplySavedApsOrder(request.ApsLineKey, loop, devices, saved);
                        controller.Loops = new List<ApsLoopGroup> { loop };
                        controllers = new List<ApsControllerWithLoops> { controller };
                    }
                    var builder = new ApsCableRecordBuilder(parser, doc, LengthMode.Route, MarkingSettings.CableFactor("aps"));
                    var records = builder.Build(controllers, comments, cancel);
                    connectionFallbackLengths = builder.ConnectionFallbackLengths;
                    return records;
                }
                case "souye":
                    return BuildSouye(doc, request, comments, cancel, messages, out souyeResult);
                default:
                {
                    var parser = new SecurityElementParser();
                    var collector = new SecurityDataCollector(parser);
                    bool all = string.IsNullOrEmpty(comments);
                    var controllers = all ? collector.CollectControllersWithLoops(doc) : collector.CollectControllersWithLoopsByParam(doc, comments);
                    if (controllers == null || controllers.Count == 0) return null;
                    var builder = new SecurityCableRecordBuilder(parser, doc, LengthMode.Route, MarkingSettings.CableFactor("security"));
                    return all ? builder.Build(controllers) : builder.Build(controllers, comments);
                }
            }
        }

        private static (ApsControllerWithLoops controller, ApsLoopGroup loop, List<FamilyInstance> devices) ApsConnection(
            Document doc, CableJournalRequest request, ApsElementParser parser, CancellationMonitor cancel, List<string> messages)
        {
            string key = request.ApsLineKey;
            var members = LineConnectionOrder.Members(doc, new[] { key });
            var empty = LineConnectionOrder.EmptyWarnings(LineConnectionOrder.Read(doc), members).FirstOrDefault();
            if (empty != null) throw new InvalidOperationException(empty);
            var controllers = new ApsDataCollector(parser).CollectApsControllersWithLoopsByParam(doc, request.Comments, cancel, key)
                ?? new List<ApsControllerWithLoops>();
            var candidates = (from controller in controllers
                              from loop in controller.Loops
                              where loop.Devices.Any(device => DeviceLineOperations.KeyOf(device.BaseInfo.Element) == key)
                              select new { controller, loop }).ToList();
            if (candidates.Count != 1)
                throw new InvalidOperationException((candidates.Count == 0 ? "Шлейф не найден у прибора." : "Найдено несколько приборов для одного шлейфа.") +
                    (messages.Count == 0 ? "" : " " + string.Join(" | ", messages.Distinct().Take(10))));
            var match = candidates[0];
            var devices = members[key];
            try { LineConnectionOrder.RequireMembers(match.loop, devices); }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(ex.Message + " " + string.Join(" | ", messages.Distinct().Take(10)), ex);
            }
            return (match.controller, match.loop, devices);
        }

        private static void ApplySavedApsOrder(string key, ApsLoopGroup loop, List<FamilyInstance> devices, LineConnectionOrder.Entry entry)
        {
            var changes = LineConnectionOrder.Compare(devices, entry);
            if (changes.NeedsReview)
                throw new InvalidOperationException($"Шлейф «{key}». {changes.Hint} Запросите previewConnectionOrder=true с этим apsLineKey и подтвердите connectionOrder.");
            LineConnectionOrder.Apply(loop, entry.Order);
        }

        private static Dictionary<string, object> PreviewApsConnection(Document doc, CableJournalRequest request)
        {
            var messages = new List<string>();
            using (JournalDialog.Capture(messages))
            using (var cancel = new TimeoutCancel())
            {
                var (controller, loop, devices) = ApsConnection(doc, request, new ApsElementParser(), cancel.Monitor, messages);
                var stored = LineConnectionOrder.Read(doc);
                bool hasSavedOrder = stored.TryGetValue(request.ApsLineKey, out var entry);
                var changes = hasSavedOrder ? LineConnectionOrder.Compare(devices, entry) : null;
                var retained = changes?.Retained;
                bool savedOrderIsCurrent = changes != null && !changes.NeedsReview;
                var suggestion = savedOrderIsCurrent
                    ? new LineConnectionOrder.Suggestion { Devices = retained, Hint = "Показан сохранённый порядок. Сверьте его с трассой." }
                    : LineConnectionOrder.Suggest(doc, controller.Controller.Element, devices, request.ApsLineKey, retained, true, false);
                try { LineConnectionOrder.ValidateAddresses(devices); }
                catch (ArgumentException ex) { messages.Add(ex.Message); }
                return new Dictionary<string, object>
                {
                    ["dryRun"] = true,
                    ["apsLineKey"] = request.ApsLineKey,
                    ["ring"] = loop.TypeLoop == TypeLoop.Annular,
                    ["savedOrderIsCurrent"] = savedOrderIsCurrent,
                    ["markingType"] = hasSavedOrder ? "connection" : "sequential",
                    ["added"] = changes?.Added.Select(device => new { uniqueId = device.UniqueId, id = RevitIds.IdOf(device.Id), address = LineConnectionOrder.Address(device) }).ToList(),
                    ["removed"] = changes?.Removed.Select(device => new { uniqueId = device.UniqueId, address = device.Address }).ToList(),
                    ["addressChanges"] = changes?.Renamed.Select(change => new { uniqueId = change.Device.UniqueId, id = RevitIds.IdOf(change.Device.Id), previous = change.Previous, current = change.Current }).ToList(),
                    ["suggestedOrder"] = suggestion.Devices.Select(device => device.UniqueId).ToList(),
                    ["devices"] = devices.Select(device => new
                    {
                        uniqueId = device.UniqueId,
                        id = RevitIds.IdOf(device.Id),
                        address = LineConnectionOrder.Address(device),
                        addressCount = ApsAddressBlock.TryCount(device, out int width) ? (int?)width : null,
                        addressLabel = LineConnectionOrder.AddressLabel(device),
                        estimated = suggestion.Estimated.Contains(device.UniqueId),
                        needsReview = suggestion.Review.Contains(device.UniqueId),
                    }).ToList(),
                    ["hint"] = changes?.NeedsReview == true ? changes.Hint + " " + suggestion.Hint : suggestion.Hint,
                    ["messages"] = messages.Distinct().Take(100).ToList(),
                };
            }
        }

        public static Dictionary<string, object> ExplainSouyePair(Document doc, McpArgs args)
        {
            Element ElementFrom(string key)
            {
                long id = args.Long(key) ?? throw new ArgumentException($"Укажите {key}.");
                return doc.GetElement(RevitIds.ToElementId(id)) ?? throw new ArgumentException($"Элемент ID {id} не найден.");
            }

            Element rack = ElementFrom("controllerElementId");
            if (!SouyeLineIdentity.IsRack(rack))
                throw new ArgumentException("controllerElementId должен указывать на стойку СОУЭ категории «Электрооборудование».");
            Element from = ElementFrom("fromElementId");
            Element to = ElementFrom("toElementId");
            if (from.Id == to.Id || (from.Id != rack.Id && !SouyeLineIdentity.IsDevice(from)) ||
                (to.Id != rack.Id && !SouyeLineIdentity.IsDevice(to)))
                throw new ArgumentException("Укажите два разных оповещателя этой стойки или стойку и её оповещатель.");
            if (!(from.Location is LocationPoint fromLocation) || !(to.Location is LocationPoint toLocation))
                throw new ArgumentException($"У обоих элементов ID {from.Id} и {to.Id} должны быть точки вставки.");

            double[] PointMm(LocationPoint location) =>
                new[] { location.Point.X * 304.8, location.Point.Y * 304.8, location.Point.Z * 304.8 };

            var mapper = SouyeMapper(args.String("parameterStandard"));
            var warnings = new List<string>();
            using (JournalDialog.Capture(warnings))
            using (var cancel = new TimeoutCancel())
            {
                var collected = new SouyeDataCollector(new SouyeElementParser(mapper)).Collect(doc,
                    DeviceMarkingOperations.CommentOf(rack), rack, from.Id == rack.Id ? to : from);
                if (!collected.IsSuccess) throw new InvalidOperationException(collected.ErrorMessage);

                var matches = collected.Groups.SelectMany(group => group.LoopGroups.Select(loop => new { group, loop }))
                    .Where(item => (from.Id == rack.Id || item.loop.Devices.Any(device => device.Element.Id == from.Id)) &&
                        (to.Id == rack.Id || item.loop.Devices.Any(device => device.Element.Id == to.Id))).ToList();
                if (matches.Count != 1)
                    throw new InvalidOperationException($"Элементы ID {from.Id} и {to.Id} не принадлежат одному шлейфу выбранной стойки.");

                var match = matches[0];
                var order = match.loop.Devices.Select(device => device.Element.Id).Prepend(rack.Id).ToList();
                int fromIndex = order.IndexOf(from.Id), toIndex = order.IndexOf(to.Id);
                double factor = MarkingSettings.CableFactor("souye");
                var builder = new SouyeCableRecordBuilder(doc, LengthMode.Route, factor);
                var result = builder.ExplainPair(match.group, match.loop, (FamilyInstance)from, (FamilyInstance)to, cancel.Monitor,
                    out string routeError, out var shaftDiagnostics);
                var response = new Dictionary<string, object>
                {
                    ["ok"] = result != null,
                    ["fromElementId"] = RevitIds.IdOf(from.Id),
                    ["toElementId"] = RevitIds.IdOf(to.Id),
                    ["controllerElementId"] = RevitIds.IdOf(rack.Id),
                    ["fromPointMm"] = PointMm(fromLocation),
                    ["toPointMm"] = PointMm(toLocation),
                    ["directDistanceM"] = SouyeCableRecordBuilder.ComputeLength(from, to),
                    ["deviceNumber"] = match.group.Controller.RackNumber,
                    ["lineNumber"] = match.loop.LoopAddress,
                    ["isJournalSegment"] = toIndex == fromIndex + 1,
                    ["warnings"] = warnings.Distinct().Take(100).ToList(),
                };
                if (result == null)
                {
                    response["error"] = routeError;
                    response["shaftDiagnostics"] = shaftDiagnostics;
                    return response;
                }

                double reserve = MarkingSettings.LineReserveM();
                double total = reserve > 0 ? JournalReviewOperations.Number((result.LengthMeters + reserve).ToString("F2")) : result.LengthMeters;
                var installation = (result.InstallationLengths ?? new CableInstallationLengths(0, 0)).Allocate(total);
                response["rawLengthM"] = result.RawLengthMeters;
                response["correctionFactor"] = factor;
                response["afterCoefficientM"] = result.RawLengthMeters * factor;
                response["roundedLengthM"] = result.LengthMeters;
                response["lineReserveM"] = reserve;
                response["finalLengthM"] = total;
                response["concealedM"] = installation.Concealed;
                response["trayM"] = installation.Tray;
                response["fallback"] = result.IsFallbackForLength;
                response["fallbackKind"] = !result.IsFallbackForLength ? null : result.RouteTrace == null ? "direct" : "bridge";
                JournalReviewOperations.AddTrace(response, result.RouteTrace, args);
                return response;
            }
        }

        public static Dictionary<string, object> DiagnoseSouyeJoint(Document doc, McpArgs args)
        {
            Element Resolve(string name)
            {
                long id = args.Long(name) ?? throw new ArgumentException($"Укажите {name}.");
                return doc.GetElement(RevitIds.ToElementId(id)) ?? throw new ArgumentException($"Элемент ID {id} не найден.");
            }

            Element first = Resolve("firstRouteElementId"), second = Resolve("secondRouteElementId");
            if (first.Id == second.Id) throw new ArgumentException("Укажите два разных кабеля.");
            var firstCurve = SouyeRouteJointDiagnostics.BoundedCurve(first);
            var secondCurve = SouyeRouteJointDiagnostics.BoundedCurve(second);
            long firstId = RevitIds.IdOf(first.Id), secondId = RevitIds.IdOf(second.Id);
            var rack = Resolve("controllerElementId");
            var device = Resolve("deviceElementId") as FamilyInstance;
            if (!SouyeLineIdentity.IsRack(rack) || device == null || !SouyeLineIdentity.IsDevice(device))
                throw new ArgumentException("Укажите стойку СОУЭ и экземпляр оповещателя.");
            long? markerId = args.Long("markerElementId");
            if (markerId.HasValue && !CableWalk.IsTransition(doc.GetElement(RevitIds.ToElementId(markerId.Value))))
                throw new ArgumentException("markerElementId должен указывать на экземпляр «ARBM_Межэтажный переход».");

            var mapper = SouyeMapper(args.String("parameterStandard"));
            var gaps = SouyeRouteJointDiagnostics.EndpointGaps(firstId, firstCurve, secondId, secondCurve)
                .Concat(SouyeRouteJointDiagnostics.EndpointGaps(secondId, secondCurve, firstId, firstCurve))
                .OrderBy(gap => gap.DistanceMm).ToList();
            var response = new Dictionary<string, object>
            {
                ["deviceElementId"] = RevitIds.IdOf(device.Id), ["controllerElementId"] = RevitIds.IdOf(rack.Id),
                ["markerElementId"] = markerId,
                ["firstRoute"] = SouyeRouteJointDiagnostics.CurveInfo(first, firstCurve),
                ["secondRoute"] = SouyeRouteJointDiagnostics.CurveInfo(second, secondCurve),
                ["endpointProjections"] = gaps.Select(gap => gap.ToResult()).ToList(),
                ["firstConnectors"] = SouyeRouteJointDiagnostics.ConnectorEvidence(first, secondId),
                ["secondConnectors"] = SouyeRouteJointDiagnostics.ConnectorEvidence(second, firstId),
            };

            var warnings = new List<string>();
            response["warnings"] = warnings;
            using (JournalDialog.Capture(warnings))
            using (var cancel = new TimeoutCancel())
            {
                var collected = new SouyeDataCollector(new SouyeElementParser(mapper)).Collect(doc,
                    DeviceMarkingOperations.CommentOf(rack), rack, device);
                if (!collected.IsSuccess)
                {
                    response["ok"] = false;
                    response["error"] = collected.ErrorMessage;
                    return response;
                }

                var matches = collected.Groups.SelectMany(group => group.LoopGroups.Select(loop => new { group, loop }))
                    .Where(item => item.loop.Devices.Any(member => member.Element.Id == device.Id)).ToList();
                if (matches.Count != 1) throw new ArgumentException("Не определён один шлейф выбранного оповещателя на указанной стойке.");

                var match = matches[0];
                response["deviceNumber"] = match.group.Controller.RackNumber;
                response["lineNumber"] = match.loop.LoopAddress;
                var builder = new SouyeCableRecordBuilder(doc, LengthMode.Route, MarkingSettings.CableFactor("souye"));
                try
                {
                    var graph = builder.DiagnoseJoint(match.group, match.loop, device, firstId, secondId, markerId, cancel.Monitor);
                    response["graph"] = graph;
                    response["ok"] = true;
                    bool separated = (bool)graph["disconnectedBoundaryFromDeviceToMarker"];
                    bool uniqueProjection = !gaps.Skip(1).Any(gap => gap.DistanceMm - gaps[0].DistanceMm <= 1.0 &&
                        !gaps[0].SameBoundary(gap));
                    if (separated && uniqueProjection)
                    {
                        response["firstSupportedGap"] = new Dictionary<string, object>
                        {
                            ["deviceSideRouteElementId"] = graph["deviceSideRouteElementId"],
                            ["markerSideRouteElementId"] = graph["markerSideRouteElementId"],
                            ["nearestEndpointProjection"] = gaps[0].ToResult(),
                            ["scope"] = "selected_route_component_boundary",
                        };
                    }
                }
                catch (SouyeRouteLayoutException ex)
                {
                    response["ok"] = false;
                    response["error"] = ex.Message;
                }
                return response;
            }
        }

        private static SouyeParameterMapper SouyeMapper(string parameterStandard)
        {
            string standard = (parameterStandard ?? "").Trim().ToLowerInvariant();
            if (standard != "eom" && standard != "adsk")
                throw new ArgumentException("Для СОУЭ укажите parameterStandard: eom или adsk.");
            return new SouyeParameterMapper(standard == "eom" ? SouyeParameterStandard.Eom : SouyeParameterStandard.Adsk,
                MarkingSettings.CurrentFloorParameter());
        }

        private static List<CableRecord> BuildSouye(Document doc, CableJournalRequest request, string comments,
                                                    CancellationMonitor cancel, List<string> messages, out SouyeBuildResult built)
        {
            built = null;
            var mapper = SouyeMapper(request.ParameterStandard);
            Element rack = null;
            if (request.ControllerElementId.HasValue)
            {
                rack = doc.GetElement(RevitIds.ToElementId(request.ControllerElementId.Value));
                if (rack == null || !SouyeLineIdentity.IsRack(rack))
                    throw new ArgumentException("controllerElementId должен указывать на стойку СОУЭ категории «Электрооборудование».");
                if (string.IsNullOrWhiteSpace(comments)) comments = DeviceMarkingOperations.CommentOf(rack);
            }
            var collected = new SouyeDataCollector(new SouyeElementParser(mapper)).Collect(doc, comments, rack);
            if (!collected.IsSuccess)
            {
                messages.Add(collected.ErrorMessage);
                return null;
            }
            List<string> errors = new SouyeDataValidator(mapper).ValidateGroups(collected.Groups);
            if (errors.Count > 0)
            {
                messages.AddRange(errors);
                return null;
            }
            var builder = new SouyeCableRecordBuilder(doc, LengthMode.Route, MarkingSettings.CableFactor("souye"))
            {
                AllowPartialResult = MarkingSettings.CurrentJournal().PartialSouyeJournal,
            };
            built = builder.Build(collected.Groups, cancel);
            if (built == null || !built.IsSuccess)
            {
                messages.Add(built?.ErrorMessage ?? "Ошибка при построении записей: результат null.");
                return null;
            }
            messages.InsertRange(0, built.SectionWarnings);
            return built.Records;
        }

        private static void ValidateTemplate(string path)
        {
            TemplateValidationResult result = new TemplateValidator().Validate(path, new TemplateStructure());
            if (!result.IsValid)
            {
                throw new ArgumentException("Шаблон не подходит: " + result.Message);
            }
        }

        private static void CheckSavePath(CableJournalRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.SavePath))
            {
                throw new ArgumentException("Укажите savePath — куда сохранить журнал (.xlsx).");
            }
            if (File.Exists(request.SavePath) && !request.Overwrite)
            {
                throw new InvalidOperationException($"Файл уже существует: {request.SavePath}. Укажите другой путь или overwrite=true.");
            }
        }

        private static Dictionary<string, object> Row(CableRecord r)
        {
            var row = new Dictionary<string, object>
            {
                ["startLevel"] = r.StartLevel,
                ["startPoint"] = r.StartPoint,
                ["endLevel"] = r.EndLevel,
                ["endPoint"] = r.EndPoint,
                ["cableType"] = r.CableType,
                ["cableCategory"] = r.CableCategory,
                ["purpose"] = r.Purpose,
                ["length"] = r.Length,
                ["fallbackLength"] = r.IsFallbackForLength,
            };
            AddRouteStatus(row, r);
            return row;
        }

        internal static void AddRouteStatus(Dictionary<string, object> row, CableRecord record)
        {
            row["routeStatus"] = record.RouteStatus.ToString().ToLowerInvariant();
            row["lengthMeters"] = record.RouteStatus != CableRouteStatus.Unconfirmed &&
                JournalRecordText.TryGetLength(record.Length, out double length) ? (object)length : null;
            if (record.RouteStatus == CableRouteStatus.Unconfirmed)
                foreach (var pair in RouteFailureFields(record.RouteFailure)) row.Add(pair.Key, pair.Value);
        }

        private static Dictionary<string, object> RouteFailureFields(TunnelFailure failure)
        {
            var joint = JournalRecordText.NearestJoint(failure);
            return new Dictionary<string, object>
            {
                ["fromDeviceId"] = failure.FromDeviceId,
                ["toDeviceId"] = failure.ToDeviceId,
                ["side"] = failure.Side.ToString(),
                ["reason"] = failure.Reason,
                ["message"] = failure.Message ?? JournalRecordText.DescribeFailure(failure),
                ["nearestJoint"] = joint == null ? null : new Dictionary<string, object>
                {
                    ["firstRouteElementId"] = joint.RouteIds[0], ["secondRouteElementId"] = joint.RouteIds[1],
                    ["distanceMm"] = joint.MeasuredMm, ["levelId"] = joint.LevelId,
                },
            };
        }

        private static Dictionary<string, object> LoopSummary(SouyeLoopSummary loop) => new Dictionary<string, object>
        {
            ["controller"] = loop.ControllerName,
            ["deviceNumber"] = loop.DeviceNumber,
            ["line"] = loop.LoopAddress,
            ["sectionConfirmed"] = loop.SectionConfirmed,
            ["unconfirmedSegmentCount"] = loop.UnconfirmedSegmentCount,
            ["calculatedSection"] = loop.SectionConfirmed ? (object)loop.CalculatedSection : null,
            ["warnings"] = loop.SectionWarning == null ? Array.Empty<string>() : new[] { loop.SectionWarning },
        };

        /// <summary>Сторожевой таймер, как в команде АПС: запрашивает отмену по истечении лимита.</summary>
        private sealed class TimeoutCancel : IDisposable
        {
            private readonly global::System.Threading.Timer _timer;

            public CancellationMonitor Monitor { get; } = new CancellationMonitor();

            public TimeoutCancel()
            {
                _timer = new global::System.Threading.Timer(_ => Monitor.RequestCancel($"timeout {Timeout}"), null, Timeout,
                    global::System.Threading.Timeout.InfiniteTimeSpan);
            }

            public void Dispose() => _timer.Dispose();
        }
    }
}
