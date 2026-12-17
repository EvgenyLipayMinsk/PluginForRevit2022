using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ARBM.CableJournalExporter.Models;
using Autodesk.Revit.DB;
using OfficeOpenXml;
using PluginForRevit2022.Mcp;

namespace PluginForRevit2022.Core
{
    internal static class JournalReviewOperations
    {
        internal static double Number(string value)
        {
            if (!JournalRecordText.TryGetLength(value, out double n))
                throw new ArgumentException("Некорректная длина: «" + value + "».");
            return n;
        }

        private static List<CableRecord> Records(Document doc, McpArgs args, List<string> messages) => CableJournalOperations.Calculate(doc, new CableJournalRequest
        {
            System = args.String("system"), Comments = args.String("comments"), ParameterStandard = args.String("parameterStandard"),
            ControllerElementId = args.Long("controllerElementId"), DryRun = true,
        }, messages);

        public static object Explain(Document doc, McpArgs args)
        {
            var messages = new List<string>(); var records = Records(doc, args, messages);
            int index = (args.Int("recordNumber") ?? 1) - 1;
            if (index < 0 || index >= records.Count) throw new ArgumentException("recordNumber должен быть от 1 до " + records.Count + ".");
            var record = records[index];
            if (record.RouteStatus == CableRouteStatus.Unconfirmed || string.IsNullOrWhiteSpace(record.Length))
            {
                var unavailable = new Dictionary<string, object>
                {
                    ["recordNumber"] = index + 1, ["records"] = records.Count, ["start"] = record.StartPoint, ["end"] = record.EndPoint,
                    ["concealedM"] = null, ["trayM"] = null,
                    ["fallback"] = record.IsFallbackForLength, ["warnings"] = messages,
                    ["summary"] = record.RouteStatus == CableRouteStatus.Unconfirmed
                        ? JournalRecordText.DescribeFailure(record.RouteFailure) : "Для записи нет длины.",
                };
                AddLengthBreakdown(unavailable, null, null, null, null, null, null);
                CableJournalOperations.AddRouteStatus(unavailable, record);
                AddTrace(unavailable, null, args);
                return unavailable;
            }
            double final = Number(record.Length), reserve = MarkingSettings.LineReserveM();
            double factor = record.CorrectionFactor;
            double rounded = record.RawLengthMeters.HasValue
                ? Rounding.CableLengthM(record.RawLengthMeters.Value * factor) : final - reserve;
            var installation = (record.InstallationLengths ?? new CableInstallationLengths(0, 0)).Allocate(final);
            var result = new Dictionary<string, object>
            {
                ["recordNumber"] = index + 1, ["records"] = records.Count, ["start"] = record.StartPoint, ["end"] = record.EndPoint,
                ["concealedM"] = installation.Concealed, ["trayM"] = installation.Tray, ["fallback"] = record.IsFallbackForLength,

                ["warnings"] = messages,
                ["summary"] = record.RawLengthMeters == null ? "Фиксированная служебная длина: геометрический маршрут для этой записи не рассчитывается." :
                    "Исходная длина → коэффициент → округление вверх → запас на строку. Точки — геометрия расчётного графа в мм во внутренних координатах Revit. ID отсутствует у служебных связей. При fallback путь может включать мост либо использовать прямое расстояние.",
            };
            AddLengthBreakdown(result, record.LengthRule, record.RawLengthMeters, factor, rounded, reserve, final);
            CableJournalOperations.AddRouteStatus(result, record);
            AddTrace(result, record.RouteTrace, args);
            return result;
        }

        internal static void AddLengthBreakdown(Dictionary<string, object> result, CableLengthRule? rule,
            double? raw, double? factor, double? rounded, double? reserve, double? final)
        {
            double? corrected = raw * factor;
            result["rule"] = rule?.ToString().ToLowerInvariant();
            result["rawLengthM"] = raw;
            result["correctionFactor"] = factor;
            result["afterCoefficientM"] = corrected;
            result["roundedLengthM"] = rounded;
            result["roundingM"] = rounded - corrected;
            result["beforeLineReserveM"] = rounded;
            result["lineReserveM"] = reserve;
            result["finalLengthM"] = final;
        }

        internal static void AddTrace(Dictionary<string, object> result, List<RouteTraceSegment> trace, McpArgs args)
        {
            int offset = Math.Max(0, args.Int("segmentOffset") ?? 0), limit = Math.Max(1, Math.Min(2000, args.Int("segmentLimit") ?? 200));
            int count = trace?.Count ?? 0;
            result["segmentCount"] = count;
            result["nextSegmentOffset"] = (long)offset + limit < count ? (object)(offset + limit) : null;
            result["segments"] = (trace ?? Enumerable.Empty<RouteTraceSegment>()).Skip(offset).Take(limit).Select(segment => new Dictionary<string, object>
            {
                ["routeElementId"] = segment.RouteElementId == 0 ? null : (object)segment.RouteElementId,
                ["virtualConnection"] = segment.RouteElementId == 0,
                ["lengthM"] = segment.LengthM,
                ["installation"] = segment.Installation,
                ["fromMm"] = segment.FromMm,
                ["toMm"] = segment.ToMm,
            }).ToList();
        }

        public static object Compare(Document doc, McpArgs args)
        {
            string path = args.String("journalPath");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("Укажите существующий journalPath (.xlsx).", path);
            double tolerance = args.Double("lengthToleranceM") ?? 0.01;
            if (tolerance < 0 || double.IsNaN(tolerance) || double.IsInfinity(tolerance)) throw new ArgumentException("lengthToleranceM должен быть неотрицательным.");
            // Проверяем формат до тяжёлого пересчёта модели.
            ExcelPackage.License.SetNonCommercialPersonal("ARBM");
            using (var book = new ExcelPackage(new FileInfo(path)))
            {
                var sheet = book.Workbook.Worksheets["Полный КЖ"] ?? throw new ArgumentException("Нужен журнал А3 с вкладкой «Полный КЖ». Текущий шаблон AerBIM этой командой не сравнивается.");
                if (sheet.Cells[1, 2].Text != "Начало трассы" || sheet.Cells[1, 10].Text != "Длина по проекту, м") throw new ArgumentException("Структура «Полный КЖ» не соответствует форме плагина.");
                var messages = new List<string>(); var records = Records(doc, args, messages);
                bool aps = string.Equals(args.String("system")?.Trim(), "aps", StringComparison.OrdinalIgnoreCase);
                var result = CompareRows(sheet, records, tolerance, aps);
                result["messages"] = messages; result["journalPath"] = Path.GetFullPath(path);
                return result;
            }
        }

        internal static Dictionary<string, object> CompareRows(ExcelWorksheet sheet, IList<CableRecord> records, double tolerance, bool aps = false)
        {
            string Endpoint(string value)
            {
                string text = (value ?? "").Trim();
                return aps
                    ? System.Text.RegularExpressions.Regex.Replace(text, @"(?<=\d)\.\.(?=\d+(?:\([^()]*\))?$)", "...")
                    : text;
            }
            string Key(string a, string b) => Endpoint(a) + "\u001f" + Endpoint(b);
            var indexed = records.Select((record, index) => new { record, number = index + 1 }).ToList();
            var notChecked = indexed.Where(item => item.record.RouteStatus == CableRouteStatus.Unconfirmed).ToList();
            var model = indexed.GroupBy(x => Key(x.record.StartPoint, x.record.EndPoint)).ToDictionary(g => g.Key, g => g.ToList());
            var seen = new HashSet<string>(); var issues = new List<Dictionary<string, object>>();
            int rows = sheet.Dimension?.End.Row ?? 1;
            for (int row = 2; row <= rows; row++)
            {
                if (Enumerable.Range(1, 13).All(c => sheet.Cells[row, c].Value == null && sheet.Cells[row, c].Formula.Length == 0)) continue;
                string key = Key(sheet.Cells[row, 2].Text, sheet.Cells[row, 3].Text);
                var kinds = new List<string>();
                if (!seen.Add(key)) kinds.Add("duplicate_excel_endpoints");
                CableRecord expected = null; int? modelRow = null;
                if (!model.TryGetValue(key, out var candidates)) kinds.Add("not_in_model");
                else if (candidates.All(item => item.record.RouteStatus == CableRouteStatus.Unconfirmed)) continue;
                else if (candidates.Count != 1) kinds.Add("ambiguous_model_endpoints");
                else { expected = candidates[0].record; modelRow = candidates[0].number; }
                bool valid = JournalRecordText.TryGetLength(sheet.Cells[row, 10].Text, out double total);
                double sum = 0, hidden = 0, tray = 0;
                for (int c = 4; c <= 7 && valid; c++)
                {
                    string cableLength = sheet.Cells[row, c].Text;
                    if (string.IsNullOrWhiteSpace(cableLength)) continue;
                    valid = JournalRecordText.TryGetLength(cableLength, out double part);
                    if (!valid) break;
                    sum += part;
                    if (c == 4) hidden = part;
                    if (c == 7) tray = part;
                }
                if (valid)
                {
                    if (Math.Abs(total - sum) > tolerance) kinds.Add("installation_sum");
                    if (expected != null && (valid = JournalRecordText.TryGetLength(expected.Length, out double expectedLength)))
                    {
                        if (Math.Abs(total - expectedLength) > tolerance) kinds.Add("design_length");
                        var allocated = (expected.InstallationLengths ?? new CableInstallationLengths(0, 0)).Allocate(expectedLength);
                        if (Math.Abs(hidden - allocated.Concealed) > tolerance || Math.Abs(tray - allocated.Tray) > tolerance) kinds.Add("installation_distribution");
                    }
                }
                if (!valid) kinds.Add("invalid_length_or_formula_cache");
                if (expected != null && sheet.Cells[row, 8].Text != (expected.CableType ?? "")) kinds.Add("cable_type");
                if (expected != null && sheet.Cells[row, 9].Text != (expected.CableCategory ?? "")) kinds.Add("cable_cores");
                if (kinds.Count > 0) issues.Add(new Dictionary<string, object> { ["excelRow"] = row, ["modelRecordNumber"] = modelRow, ["start"] = sheet.Cells[row, 2].Text, ["end"] = sheet.Cells[row, 3].Text, ["kinds"] = kinds });
            }
            var missing = model.Where(p => !seen.Contains(p.Key)).SelectMany(p => p.Value)
                .Where(p => p.record.RouteStatus != CableRouteStatus.Unconfirmed)
                .Select(p => new { recordNumber = p.number, start = p.record.StartPoint, end = p.record.EndPoint }).ToList();
            var skipped = notChecked.Take(300).Select(item =>
            {
                var row = new Dictionary<string, object> { ["modelRecordNumber"] = item.number, ["start"] = item.record.StartPoint, ["end"] = item.record.EndPoint };
                CableJournalOperations.AddRouteStatus(row, item.record);
                return row;
            }).ToList();
            return new Dictionary<string, object> { ["ok"] = issues.Count == 0 && missing.Count == 0, ["issueCount"] = issues.Count, ["issues"] = issues.Take(300).ToList(), ["missingInExcelCount"] = missing.Count, ["missingInExcel"] = missing.Take(300).ToList(), ["modelRecords"] = records.Count,
                ["notCheckedCount"] = notChecked.Count, ["notChecked"] = skipped,
                ["summary"] = "Сопоставление по точным обозначениям начала/конца, без записи в Excel или модель. После переименования устройства строка будет показана как отсутствующая/лишняя. Формулы сверяются по сохранённым значениям: пересчитайте и сохраните книгу в Excel перед проверкой." +
                    (notChecked.Count > 0 ? $" Не проверено: {notChecked.Count} (ход не подтверждён)." : "") };
        }
    }
}
