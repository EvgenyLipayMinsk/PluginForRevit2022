using ARBM.CableJournalExporter.Models;
using ARBM.CableJournalExporter.Services;
using ARBM.CableJournalExporter.Systems.Souye.Models;
using Autodesk.Revit.DB;
using System;
using PluginForRevit2022.Core;
using System.Collections.Generic;
using System.Linq;

namespace ARBM.CableJournalExporter.Systems.Souye
{
    /// <summary>
    /// Сводная информация по одному шлейфу СОУЭ для отображения в итоговом окне команды.
    /// Формируется в <see cref="SouyeCableRecordBuilder"/> и передаётся в команду
    /// через <see cref="SouyeBuildResult.LoopSummaries"/>.
    /// </summary>
    public class SouyeLoopSummary
    {
        /// <summary>Номер шлейфа.</summary>
        public int LoopAddress { get; set; }
        public int? DeviceNumber { get; set; }
        internal string ControllerName { get; set; }

        /// <summary>Количество оповещателей в шлейфе.</summary>
        public int DeviceCount { get; set; }

        /// <summary>Суммарная мощность оповещателей шлейфа, Вт.</summary>
        public double TotalPower { get; set; }

        /// <summary>Суммарная протяжённость шлейфа, м.</summary>
        public double TotalLength { get; set; }

        /// <summary>Расчётное сечение кабеля, мм².</summary>
        public double CalculatedSection { get; set; }

        public bool SectionConfirmed => RouteFailures.Count == 0;
        public int UnconfirmedSegmentCount => RouteFailures.Count;
        internal IReadOnlyList<TunnelFailure> RouteFailures { get; set; } = Array.Empty<TunnelFailure>();

        /// <summary>
        /// Подобранный кабель из справочника <see cref="SouyeCableCatalog"/>.
        /// Используется для заполнения колонок «Марка кабеля» и «Категория» в итоговой таблице.
        /// </summary>
        public SouyeCableSpec CableSpec { get; set; }

        internal string SectionWarning
        {
            get
            {
                if (!SectionConfirmed)
                {
                    string pairs = string.Join("; ", RouteFailures.OrderBy(failure => failure.FromDeviceId)
                        .ThenBy(failure => failure.ToDeviceId).Select(failure =>
                            $"ID {failure.FromDeviceId} → ID {failure.ToDeviceId}, сторона: {failure.Side}, причина: {failure.Reason}"));
                    return $"{ControllerName}, шлейф {LoopAddress}: сечение не определено, " +
                        $"ход трассы не подтверждён для пар ({UnconfirmedSegmentCount}): {pairs}. Кабель не подобран.";
                }
                if (CableSpec != null) return null;
                string section = SouyeCableCatalog.FormatCrossSection(CalculatedSection);
                string limit = SouyeCableCatalog.FormatCrossSection(SouyeCableCatalog.MaxAllowedCrossSection);
                string reason = CalculatedSection > SouyeCableCatalog.MaxAllowedCrossSection ? $" превышает предел {limit} мм²" : "";
                return $"{ControllerName}, шлейф {LoopAddress}: расчётное сечение {section} мм²{reason}. Кабель не подобран.";
            }
        }
    }

    /// <summary>
    /// Результат построения записей кабельного журнала СОУЭ.
    /// Содержит либо список готовых записей со сводкой по шлейфам,
    /// либо сообщение об ошибке построения.
    /// </summary>
    public class SouyeBuildResult
    {
        /// <summary>
        /// Список записей кабельного журнала.
        /// Равен <c>null</c>, если построение завершилось с ошибкой.
        /// </summary>
        public List<CableRecord> Records { get; private set; }

        /// <summary>
        /// Сводная информация по каждому шлейфу: мощность, длина, расчётное сечение, кабель.
        /// Используется в итоговом диалоговом окне команды.
        /// Равен <c>null</c>, если построение завершилось с ошибкой.
        /// </summary>
        public List<SouyeLoopSummary> LoopSummaries { get; private set; }

        /// <summary>
        /// Сообщение об ошибке.
        /// Равно <c>null</c>, если построение выполнено успешно.
        /// </summary>
        public string ErrorMessage { get; private set; }

        /// <summary>Признак успешного завершения построения.</summary>
        public bool IsSuccess => ErrorMessage == null;

        internal IEnumerable<string> SectionWarnings =>
            LoopSummaries?.Select(summary => summary.SectionWarning).Where(warning => warning != null) ?? Enumerable.Empty<string>();

        internal IReadOnlyList<TunnelFailure> TunnelFailures => LoopSummaries == null
            ? Array.Empty<TunnelFailure>()
            : LoopSummaries.SelectMany(summary => summary.RouteFailures)
                .GroupBy(failure => (failure.FromDeviceId, failure.ToDeviceId)).Select(group => group.First()).ToArray();

        private SouyeBuildResult() { }

        /// <summary>Создаёт успешный результат со списком записей и сводкой по шлейфам.</summary>
        public static SouyeBuildResult Success(List<CableRecord> records, List<SouyeLoopSummary> loopSummaries)
            => new SouyeBuildResult { Records = records, LoopSummaries = loopSummaries };

        /// <summary>Создаёт результат с ошибкой построения журнала.</summary>
        public static SouyeBuildResult Failure(string errorMessage)
            => new SouyeBuildResult { ErrorMessage = errorMessage };
    }

    /// <summary>
    /// Строит список записей кабельного журнала (<see cref="CableRecord"/>) из доменной
    /// модели СОУЭ (<see cref="SouyeControllerWithLoops"/>).
    /// <para>
    /// Алгоритм для каждого шлейфа:
    /// <list type="number">
    ///   <item>Рассчитываются длины всех сегментов шлейфа через <see cref="LoggedRouteLengthCalculator"/>.</item>
    ///   <item>По суммарной длине и мощности рассчитывается сечение кабеля по формуле:
    ///     S = (ρ × 2L × P) / (U × U_пад).</item>
    ///   <item>Если кабель не подобран, в журнале указывается расчётное сечение, а в сводке — предупреждение.</item>
    ///   <item>По сечению подбирается кабель из <see cref="SouyeCableCatalog"/>.</item>
    ///   <item>Формируются записи КЖ для каждого сегмента шлейфа.</item>
    /// </list>
    /// </para>
    /// </summary>
    public class SouyeCableRecordBuilder
    {
        private const string PurposeValue = "Шлейф СОУЭ";

        private readonly LoggedRouteLengthCalculator _routeCalculator; // logged wrapper
        private readonly Document _doc;
        private readonly LengthMode _mode;
        private readonly double _correctionFactor;
        private CancellationMonitor _currentCancel;
        internal bool AllowPartialResult { get; set; }

        /// <summary>
        /// Вспомогательный класс для хранения результата расчёта длины сегмента.
        /// Содержит саму длину и флаг, указывающий, была ли использована fallback-логика.
        /// </summary>
        internal sealed class SegmentLengthResult
        {
            /// <summary>Длина сегмента в метрах.</summary>
            public double LengthMeters { get; set; }
            public CableInstallationLengths InstallationLengths { get; set; }
            public double RawLengthMeters { get; set; }
            public CableLengthRule? LengthRule { get; set; }
            public double CorrectionFactor { get; set; }
            public List<RouteTraceSegment> RouteTrace { get; set; }

            /// <summary>
            /// Флаг, указывающий, что длина была рассчитана с использованием fallback-метода
            /// (прямое расстояние вместо маршрута по трассам).
            /// </summary>
            public bool IsFallbackForLength { get; set; }
            public TunnelFailure RouteFailure { get; set; }
            public bool IsRouteUnconfirmed => RouteFailure != null;
        }

        /// <summary>
        /// Инициализирует новый экземпляр <see cref="SouyeCableRecordBuilder"/>.
        /// </summary>
        /// <param name="doc">Активный документ Revit (требуется калькулятору длин).</param>
        /// <param name="mode">Режим расчёта длины (Direct или Route).</param>
        /// <param name="correctionFactor">Коэффициент корректировки, по умолчанию 1.</param>
        public SouyeCableRecordBuilder(Document doc, LengthMode mode, double correctionFactor = 1)
        {
            _doc = doc ?? throw new ArgumentNullException(nameof(doc));
            _mode = mode;
            _correctionFactor = correctionFactor;

            // Use the logged wrapper so that BuildGraphsByLevel and route computations are profiled.
            _routeCalculator = new LoggedRouteLengthCalculator();
        }

        /// <summary>
        /// Строит список записей кабельного журнала для всех шлейфов СОУЭ.
        /// Поддерживает cooperative cancellation через опциональный <paramref name="cancel"/>.
        /// </summary>
        /// <param name="data">Доменная модель, прошедшая валидацию в <see cref="SouyeDataValidator"/>.</param>
        /// <param name="doc">Активный документ Revit (требуется калькулятору длин).</param>
        /// <param name="cancel">Опциональный монитор отмены для поддержки cooperative cancellation.</param>
        /// <returns>
        /// <see cref="SouyeBuildResult.Success"/> со списком записей, или
        /// <see cref="SouyeBuildResult.Failure"/> с сообщением об ошибке построения.
        /// </returns>
        public SouyeBuildResult Build(IReadOnlyList<SouyeControllerWithLoops> groups, CancellationMonitor cancel = null)
        {
            var records = new List<CableRecord>();
            var summaries = new List<SouyeLoopSummary>();
            foreach (var group in groups)
            {
                var result = Build(group, group.Controller.CommentsValue, cancel);
                if (!result.IsSuccess)
                {
                    string label = group.Controller.RackNumber.HasValue ? $"Прибор {group.Controller.RackNumber}: " : "";
                    return SouyeBuildResult.Failure(label + result.ErrorMessage);
                }
                records.AddRange(result.Records);
                summaries.AddRange(result.LoopSummaries);
            }
            return SouyeBuildResult.Success(records, summaries);
        }

        public SouyeBuildResult Build(SouyeControllerWithLoops data, string param = "", CancellationMonitor cancel = null)
        {
            var records = new List<CableRecord>();
            var loopSummaries = new List<SouyeLoopSummary>();

            // Save current monitor for inner calls
            _currentCancel = cancel;

            var scopes = data.LoopGroups.Where(group => Scoped(data, group))
                .GroupBy(group => (zones: group.FunctionalZones, comment: RouteComment(group))).ToList();
            var filters = scopes.ToDictionary(scope => scope.Key,
                scope => ScopedFilter(data, scope.Key.zones, scope.Key.comment));
            _routeCalculator.Inner.ReuseSouyeTopologyFor(scopes.Where(scope => scope.Count() > 1).Select(scope => filters[scope.Key]));

            bool legacyGraph = false;
            foreach (var loopGroup in data.LoopGroups)
            {
                if (cancel?.IsCancellationRequested == true)
                    throw new OperationCanceledException("Cancelled during building records.");

                bool scoped = Scoped(data, loopGroup);
                if (scoped || !legacyGraph)
                {
                    string comment = scoped ? RouteComment(loopGroup) : param;
                    Func<Element, bool> filter = scoped ? filters[(loopGroup.FunctionalZones, comment)] : null;
                    BuildLoopGraph(data, loopGroup, comment, filter, cancel, diagnosePair: false);
                    legacyGraph = !scoped;
                }
                SouyeBuildResult loopResult;
                try
                {
                    loopResult = BuildLoopRecords(data.Controller, loopGroup, _doc, cancel);
                }
                catch (SouyeRouteLayoutException ex) when (ex.Failure != null)
                {
                    throw new SouyeRouteLayoutException($"Стойка «{data.Controller.ProductName}», линия {loopGroup.LoopAddress}. {ex.Failure.Message}",
                        ex.Failure);
                }
                if (!loopResult.IsSuccess)
                    return SouyeBuildResult.Failure(loopResult.ErrorMessage);

                records.AddRange(loopResult.Records);

                loopSummaries.AddRange(loopResult.LoopSummaries);
            }

            return SouyeBuildResult.Success(records, loopSummaries);
        }

        private static bool Scoped(SouyeControllerWithLoops data, SouyeLoopGroup loop) =>
            data.Controller.RackNumber.HasValue && loop.Devices.Exists(device => !device.UsesLegacyNumber);

        private static string RouteComment(SouyeLoopGroup loop) =>
            DeviceMarkingOperations.CommentOf(loop.Devices[0].Element).ToUpperInvariant();

        private Func<Element, bool> ScopedFilter(SouyeControllerWithLoops data, bool zones, string comment) =>
            SouyeLineIdentity.RouteScope(_doc, zones ? null : data.Controller.HousingBlock,
                data.Controller.RackNumber.Value, comment, zones);

        private void BuildLoopGraph(SouyeControllerWithLoops data, SouyeLoopGroup loop, string comment,
            Func<Element, bool> filter, CancellationMonitor cancel, bool diagnosePair)
        {
            var routeData = new SouyeControllerWithLoops
            {
                Controller = data.Controller,
                LoopGroups = filter != null ? new List<SouyeLoopGroup> { loop }
                    : data.LoopGroups.FindAll(group => group.Devices.TrueForAll(device => device.UsesLegacyNumber)),
            };
            if (cancel?.IsCancellationRequested == true) throw new OperationCanceledException("Cancelled before SOUYE graph build.");
            _routeCalculator.Inner.ContinueOnTunnelFailure = !diagnosePair && _mode == LengthMode.Route && AllowPartialResult;
            if (diagnosePair) _routeCalculator.Inner.BuildSouyeDiagnosticGraph(_doc, routeData, comment, filter);
            else _routeCalculator.BuildGraphsByLevel(_doc, routeData, comment, cancel, filter);
            if (_routeCalculator.BuildError != null)
                throw new SouyeRouteLayoutException($"Стойка «{data.Controller.ProductName}», линия {loop.LoopAddress}. {_routeCalculator.BuildError}",
                    _routeCalculator.Inner.LastFailure);
        }

        private void BuildDiagnosticLoopGraph(SouyeControllerWithLoops data, SouyeLoopGroup loop, CancellationMonitor cancel)
        {
            bool scoped = Scoped(data, loop);
            string comment = scoped ? RouteComment(loop) : data.Controller.CommentsValue;
            var filter = scoped ? ScopedFilter(data, loop.FunctionalZones, comment) : null;
            BuildLoopGraph(data, loop, comment, filter, cancel, diagnosePair: true);
        }

        internal Dictionary<string, object> DiagnoseJoint(SouyeControllerWithLoops data, SouyeLoopGroup loop,
            FamilyInstance device, long firstRoute, long secondRoute, long? markerId, CancellationMonitor cancel)
        {
            BuildDiagnosticLoopGraph(data, loop, cancel);
            return _routeCalculator.Inner.DiagnoseRouteJoint(device, firstRoute, secondRoute, markerId);
        }

        internal SegmentLengthResult ExplainPair(SouyeControllerWithLoops data, SouyeLoopGroup loop,
            FamilyInstance from, FamilyInstance to, CancellationMonitor cancel, out string routeError,
            out Dictionary<string, object> shaftDiagnostics)
        {
            _currentCancel = cancel;
            routeError = null;
            shaftDiagnostics = null;
            bool graphBuilt = false;
            try
            {
                BuildDiagnosticLoopGraph(data, loop, cancel);
                graphBuilt = true;
                if (!_routeCalculator.Inner.ValidateSouyeDiagnosticPair(_doc, from, to))
                    throw new SouyeRouteLayoutException(_routeCalculator.Inner.TunnelError, _routeCalculator.Inner.LastFailure);
                return CalculateLengthSmart(from, to, _doc, cancel);
            }
            catch (SouyeRouteLayoutException ex)
            {
                routeError = ex.Message;
                shaftDiagnostics = _routeCalculator.Inner.DescribeSouyeTunnelFailure(_doc, from, to, graphBuilt);
                if (ex.Failure != null)
                {
                    shaftDiagnostics["side"] = ex.Failure.Side.ToString();
                    shaftDiagnostics["relevantHints"] = ex.Failure.RelevantHints;
                    shaftDiagnostics["candidates"] = ex.Failure.Candidates;
                }
                return null;
            }
        }

        // ─── Построение записей одного шлейфа ────────────────────────────────────

        /// <summary>
        /// Строит записи кабельного журнала для одного шлейфа.
        /// <para>
        /// Длины всех сегментов рассчитываются до формирования записей,
        /// поскольку суммарная длина шлейфа нужна для расчёта сечения кабеля.
        /// </para>
        /// </summary>
        private SouyeBuildResult BuildLoopRecords(
            SouyeControllerInfo controller,
            SouyeLoopGroup loopGroup,
            Document doc,
            CancellationMonitor cancel = null)
        {
            var devices = loopGroup.Devices;

            // ── Шаг 1: рассчитать длины всех сегментов шлейфа ────────────────────
            // Сегмент 0: контроллер → первое устройство
            // Сегменты 1..N-1: устройство[i] → устройство[i+1]
            var segmentLengths = new List<SegmentLengthResult>();

            if (cancel?.IsCancellationRequested == true)
                throw new OperationCanceledException("Cancelled during length calculation.");

            var controllerToFirst = CalculateLengthSmart(controller.Element, devices[0].Element, doc, cancel);
            segmentLengths.Add(controllerToFirst);

            for (int i = 0; i < devices.Count - 1; i++)
            {
                if (cancel?.IsCancellationRequested == true)
                    throw new OperationCanceledException("Cancelled during length calculation.");

                var segmentLength = CalculateLengthSmart(devices[i].Element, devices[i + 1].Element, doc, cancel);
                segmentLengths.Add(segmentLength);
            }

            // ── Шаг 2: рассчитать суммарную длину шлейфа ─────────────────────────
            var routeFailures = segmentLengths.Where(segment => segment.IsRouteUnconfirmed)
                .Select(segment => segment.RouteFailure).ToList();
            double totalLength = segmentLengths.Where(segment => !segment.IsRouteUnconfirmed).Sum(segment => segment.LengthMeters);

            // Запас добавляется только к строкам с длиной. Это та же длина, которая попадёт в журнал.
            totalLength += MarkingSettings.LineReserveM() * (segmentLengths.Count - routeFailures.Count);

            // ── Шаг 3: рассчитать требуемое сечение кабеля ───────────────────────
            bool sectionConfirmed = routeFailures.Count == 0;
            double calculatedSection = sectionConfirmed
                ? SouyeCableCatalog.CalculateCrossSection(loopGroup.TotalPower, totalLength) : 0;
            var cableSpec = !sectionConfirmed || calculatedSection > SouyeCableCatalog.MaxAllowedCrossSection
                ? null : SouyeCableCatalog.GetByCrossSection(calculatedSection);
            string cableType = cableSpec?.CableType ?? "Кабель не подобран";
            string cableCategory = !sectionConfirmed ? "Расч. не определено" :
                cableSpec?.CableCategory ?? $"Расч. {SouyeCableCatalog.FormatCrossSection(calculatedSection)} мм²";

            // ── Шаг 6: сформировать записи КЖ ────────────────────────────────────
            var records = new List<CableRecord>();

            // Сегмент 0: контроллер → первое устройство шлейфа
            records.Add(new CableRecord
            {
                StartLevel    = controller.Floor,
                StartPoint    = FormatControllerPoint(controller),
                EndLevel      = devices[0].Floor,
                EndPoint      = FormatDevicePoint(devices[0]),
                CableType     = cableType,
                CableCategory = cableCategory,
                Purpose       = PurposeValue,
                Length        = segmentLengths[0].IsRouteUnconfirmed ? "" : FormatLength(segmentLengths[0].LengthMeters),
                RouteFailure = segmentLengths[0].RouteFailure,
                IsFallbackForLength = segmentLengths[0].IsFallbackForLength,
                InstallationLengths = segmentLengths[0].InstallationLengths,
                RawLengthMeters = segmentLengths[0].IsRouteUnconfirmed ? (double?)null : segmentLengths[0].RawLengthMeters,
                LengthRule = segmentLengths[0].LengthRule,
                CorrectionFactor = segmentLengths[0].CorrectionFactor,
                RouteTrace = segmentLengths[0].RouteTrace,
                ColumnMap = new ExcelColumnMap()
            });

            // Сегменты 1..N-1: между соседними устройствами шлейфа
            for (int i = 0; i < devices.Count - 1; i++)
            {
                records.Add(new CableRecord
                {
                    StartLevel    = devices[i].Floor,
                    StartPoint    = FormatDevicePoint(devices[i]),
                    EndLevel      = devices[i + 1].Floor,
                    EndPoint      = FormatDevicePoint(devices[i + 1]),
                    CableType     = cableType,
                    CableCategory = cableCategory,
                    Purpose       = PurposeValue,
                    Length        = segmentLengths[i + 1].IsRouteUnconfirmed ? "" : FormatLength(segmentLengths[i + 1].LengthMeters),
                    RouteFailure = segmentLengths[i + 1].RouteFailure,
                    IsFallbackForLength = segmentLengths[i + 1].IsFallbackForLength,
                    InstallationLengths = segmentLengths[i + 1].InstallationLengths,
                    RawLengthMeters = segmentLengths[i + 1].IsRouteUnconfirmed ? (double?)null : segmentLengths[i + 1].RawLengthMeters,
                    LengthRule = segmentLengths[i + 1].LengthRule,
                    CorrectionFactor = segmentLengths[i + 1].CorrectionFactor,
                    RouteTrace = segmentLengths[i + 1].RouteTrace,
                    ColumnMap = new ExcelColumnMap()
                });
            }

            // ── Создаём сводку по шлейфу ──────────────────────────────────────────
            var loopSummary = new SouyeLoopSummary
            {
                LoopAddress = loopGroup.LoopAddress,
                DeviceNumber = controller.RackNumber,
                ControllerName = FormatControllerPoint(controller),
                DeviceCount = devices.Count,
                TotalPower = loopGroup.TotalPower,
                TotalLength = totalLength,
                CalculatedSection = calculatedSection,
                CableSpec = cableSpec,
                RouteFailures = routeFailures.AsReadOnly()
            };

            // Возвращаем результат с записями И сводкой
            return SouyeBuildResult.Success(records, new List<SouyeLoopSummary> { loopSummary });
        }

        // ─── Форматирование точек подключения ────────────────────────────────────

        /// <summary>
        /// Формирует текстовое обозначение точки подключения для контроллера.
        /// </summary>
        private static string FormatControllerPoint(SouyeControllerInfo controller)
        {
            string name = !string.IsNullOrWhiteSpace(controller.HousingBlock)
                ? $"{controller.HousingBlock}.{controller.ProductName}"
                : controller.ProductName;
            return controller.RackContainsSeveralDevices ? $"{name} / прибор {controller.RackNumber}" : name;
        }

        /// <summary>
        /// Формирует текстовое обозначение точки подключения для оповещателя.
        /// </summary>
        private static string FormatDevicePoint(SouyeDeviceInfo device)
        {
            string prefix = string.IsNullOrWhiteSpace(device.HousingBlock) ? "" : device.HousingBlock + ".";
            if (device.RackNumber.HasValue)
                return $"{prefix}{device.Bco}.{device.RackNumber}.{device.LoopAddressParsed}.{device.ElementMarkParsed}";
            return $"{prefix}{device.Bco}.{device.LoopAddressRaw}.{device.ElementMarkRaw}";
        }

        // ─── Расчёт длины ─────────────────────────────────────────────────────────

        /// <summary>
        /// Рассчитывает прямое расстояние между двумя элементами Revit по их центроидам.
        /// </summary>
        /// <returns>Расстояние в метрах.</returns>
        internal static double ComputeLength(Element from, Element to)
        {
            var p1 = (from.Location as LocationPoint)?.Point;
            var p2 = (to.Location as LocationPoint)?.Point;

            if (p1 == null || p2 == null)
                return 0;

            return p1.DistanceTo(p2) * 0.3048; // Преобразуем из футов в метры
        }

        /// <summary>
        /// Рассчитывает длину кабеля между двумя элементами с поддержкой различных режимов расчёта.
        /// <para>
        /// Реализует логику на основе режима <see cref="LengthMode"/>:
        /// - <c>Direct</c>: использует прямое расстояние между центроидами элементов.
        /// - <c>Route</c>: использует маршрут по трассам; при невозможности расчёта маршрута
        ///   переходит на прямое расстояние с установкой флага <c>IsFallbackForLength</c>.
        /// </para>
        /// Поддерживает cooperative cancellation через <paramref name="cancel"/>.
        /// Длина округляется в большую сторону до целого значения и умножается на коэффициент корректировки.
        /// </summary>
        /// <returns><see cref="SegmentLengthResult"/> с длиной в метрах и флагом использования fallback.</returns>
        private SegmentLengthResult CalculateLengthSmart(Element from, Element to, Document doc, CancellationMonitor cancel = null)
        {
            if (cancel?.IsCancellationRequested == true)
                throw new OperationCanceledException("Cancelled before CalculateLengthSmart.");

            var result = new SegmentLengthResult { CorrectionFactor = _correctionFactor };

            if (_mode == LengthMode.Direct)
            {
                result.LengthRule = CableLengthRule.Direct;
                result.RawLengthMeters = ComputeLength(from, to);
                result.LengthMeters = Rounding.CableLengthM(result.RawLengthMeters * _correctionFactor);
                return result;
            }

            if (_mode == LengthMode.Route)
            {
                // Вызываем расчёт маршрута через logged wrapper с поддержкой отмены
                double lengthFeet = _routeCalculator.ComputeShortestRouteBetweenDevices(from, to, "", _currentCancel);

                if (cancel?.IsCancellationRequested == true)
                    throw new OperationCanceledException("Cancelled after route computation.");

                if (_routeCalculator.Inner.ContinueOnTunnelFailure && _routeCalculator.Inner.LastRouteFailure != null)
                {
                    result.RouteFailure = _routeCalculator.Inner.LastRouteFailure;
                    return result;
                }

                // Если маршрут не найден (бесконечность), используем fallback-логику
                if (_routeCalculator.Inner.TunnelError != null)
                    throw new SouyeRouteLayoutException(_routeCalculator.Inner.TunnelError, _routeCalculator.Inner.LastRouteFailure);
                if (double.IsInfinity(lengthFeet))
                {
                    result.IsFallbackForLength = true;
                    result.LengthRule = CableLengthRule.Direct;
                    result.RawLengthMeters = ComputeLength(from, to);
                    result.LengthMeters = Rounding.CableLengthM(result.RawLengthMeters * _correctionFactor);
                }
                else
                {
                    // Преобразуем из футов в метры, умножаем на коэффициент корректировки и округляем в большую сторону
                    result.LengthMeters = Rounding.CableLengthM(lengthFeet * 0.3048 * _correctionFactor);
                    result.InstallationLengths = _routeCalculator.Inner.LastRouteInstallation;
                    result.RawLengthMeters = lengthFeet * 0.3048;
                    result.RouteTrace = _routeCalculator.Inner.LastRouteTrace;
                    // Путь найден только через «мост» между разрывами трасс — длина не по трассе.
                    result.LengthRule = _routeCalculator.LastRouteBridged ? CableLengthRule.Bridge : CableLengthRule.Route;
                    if (_routeCalculator.LastRouteBridged || _routeCalculator.LastRouteFarFromTrace || _routeCalculator.LastRouteTooLong)
                        result.IsFallbackForLength = true;
                }
            }

            return result;
        }

        /// <summary>
        /// Преобразует длину кабеля в метрах в строку с одним знаком после запятой.
        /// Пример: <c>12.5</c> → <c>"12,5"</c>.
        /// </summary>
        private static string FormatLength(double lengthMeters)
        {
            return lengthMeters.ToString("F1",
                System.Globalization.CultureInfo.CurrentCulture);
        }
    }
}
