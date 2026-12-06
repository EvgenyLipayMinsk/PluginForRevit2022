using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using OfficeOpenXml;
using OfficeOpenXml.Style;
using ARBM.CableJournalExporter.Models;
using ARBM.CableJournalExporter.Services;
using ARBM.CableJournalExporter.Systems.Souye;

class FormSmoke
{
    private static void ApsRangeLabels(string output, string template, JournalFormExporter legacy)
    {
        const string expectedStart = "M2.7.BTH.1.95...98(3.16)";
        const string expectedEnd = "M2.7.BTH.1.99";
        var start = new ApsDeviceInfo
        {
            BuildingCode = "M2", ControllerNumber = 7, SystemCode = "BTH", LineNumber = 1,
            DeviceNumberInLine = 95, AddressCount = 4, ZkpsText = "3.16",
        };
        var end = new ApsDeviceInfo
        {
            BuildingCode = "M2", ControllerNumber = 7, SystemCode = "BTH", LineNumber = 1,
            DeviceNumberInLine = 99,
        };
        var records = new List<CableRecord> { new CableRecord
        {
            ColumnMap = new ExcelColumnMap(), StartPoint = start.ToString(), EndPoint = end.ToString(),
            StartLevel = "3", EndLevel = "3", Length = "12",
        } };
        string cable = expectedStart + "-" + expectedEnd;
        string a3 = Path.Combine(output, "aps-range-a3.xlsx");
        JournalFormExporter.ExportA3(a3, records);
        using (var book = new ExcelPackage(new FileInfo(a3)))
        {
            var full = book.Workbook.Worksheets["Полный КЖ"];
            Require(full.Cells["A2"].Text == cable && full.Cells["B2"].Text == expectedStart &&
                full.Cells["C2"].Text == expectedEnd, "A3 full journal changed the APS label");
            book.Workbook.Calculate();
            var print = book.Workbook.Worksheets["КЖ 1"];
            Require(print.Cells["D8"].Text == cable && print.Cells["I8"].Text == expectedStart &&
                print.Cells["U8"].Text == expectedEnd, "A3 print sheet changed the APS label");
        }
        string aerbim = Path.Combine(output, "aps-range-aerbim.xlsx");
        legacy.ExportCableRecords(template, aerbim, records, null, open: false);
        using (var book = new ExcelPackage(new FileInfo(aerbim)))
        {
            book.Workbook.Calculate();
            var sheet = book.Workbook.Worksheets[0];
            Require(sheet.Cells["B3"].Text == cable && sheet.Cells["D3"].Text == expectedStart &&
                sheet.Cells["F3"].Text == expectedEnd, "AerBIM journal changed the APS label");
        }
        Console.WriteLine("PASS: complete APS range labels and cable designations in both Excel forms");
    }
    static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    static int Main(string[] args)
    {
        try
        {
            ExcelPackage.License.SetNonCommercialPersonal("ARBM");
            Directory.CreateDirectory(args[1]);
            foreach (int count in new[] { 1, 44, 45, 93, 94, 1203 })
            {
                var records = new List<CableRecord>();
                for (int i=0; i<count; i++) records.Add(new CableRecord
                {
                    StartPoint = "A.ARK.1." + i, EndPoint = "A.BTH.1." + (i+1), StartLevel = "1", EndLevel = "2",
                    CableType = "КПСЭнг(А)-FRHF", CableCategory = "1х2х0,75", Length = i == 0 ? "8,00" : "12,5", IsFallbackForLength = i == 0
                });
                string path = Path.Combine(args[1], "a3-" + count + ".xlsx");
                JournalFormExporter.ExportA3(path, records);
                using (var workbook = new ExcelPackage(new FileInfo(path)))
                {
                    Require(workbook.Workbook.Worksheets.Count == 2 + (Math.Max(0, count - 44) + 48) / 49, "Pagination");
                    int actual=0;
                    foreach (var ws in workbook.Workbook.Worksheets)
                    {
                        if (ws.Name == "Полный КЖ") continue;
                        Require(ws.Cells["D2"].Text == "Обозначение кабеля, провода", "Header");
                        bool isFirst = ws.Name == "КЖ 1";
                        Require(ws.Cells[isFirst ? "BN57" : "BS59"].GetValue<int>() == ws.Index, "Page number");
                        if (!isFirst)
                        {
                            Require(ws.Cells["BS58"].Text == "Лист", "Continuation stamp");
                            Require(ws.Cells["D54"].Text.IndexOf("Примечания", StringComparison.Ordinal) < 0, "First-page notes repeated");
                            Require(ws.Cells["AX56"].Text == "", "Large stamp repeated");
                        }
                        double height = 0;
                        for (int r = 1; r <= 61; r++) height += ws.Row(r).Height;
                        Require(height >= 985 && height <= 1010, "A3 height does not fill page: " + height);
                        for (int row=8; row <= (isFirst ? 51 : 56); row++)
                        {
                            if (!string.IsNullOrEmpty(ws.Cells[row,4].Text))
                            {
                                actual++;
                                Require(ws.Cells[row,33].GetValue<double>() == (actual == 1 ? 8 : 12.5), "Hidden length");
                                Require(ws.Cells[row,53].GetValue<double>() == (actual == 1 ? 8 : 12.5), "Design length");
                                if (actual == 1) Require(ws.Cells[row,33].Style.Numberformat.Format == "General" && ws.Cells[row,53].Style.Numberformat.Format == "General", "Integer cell has a decimal separator in its Excel number format");
                                Require(!ws.Cells[row,33].Text.EndsWith(",") && !ws.Cells[row,33].Text.EndsWith(".") && !ws.Cells[row,53].Text.EndsWith(",") && !ws.Cells[row,53].Text.EndsWith("."), "Trailing decimal separator: " + ws.Cells[row,33].Text);
                                Require(ws.Cells[row,43].Text == "КПСЭнг(А)-FRHF", "Cable brand");
                                Require(ws.Cells[row,48].Text == "1х2х0,75", "Cable cores");
                            }
                            foreach (int col in new[] {34,35,39,58,63,68})
                                Require(string.IsNullOrEmpty(ws.Cells[row,col].Text), "Unfilled installation/actual column");
                        }
                        int pageStart = isFirst ? 0 : 44 + (ws.Index - 2) * 49;
                        int lastRow = 7 + Math.Min(isFirst ? 44 : 49, count - pageStart);
                        for (int c = 4; c <= 72; c++)
                        {
                            Require(ws.Cells[lastRow,c].Style.Border.Bottom.Style == ExcelBorderStyle.Medium, "Last row border: " + c);
                            Require(ws.Cells[lastRow,c].Style.Border.Bottom.Color.Rgb == "FF000000", "Last row border color");
                        }
                        Require(ws.Cells[lastRow,73].Style.Border.Bottom.Style != ExcelBorderStyle.Medium, "Border extends beyond table");
                        Require(ws.PrinterSettings.PaperSize == ePaperSize.A3 && ws.PrinterSettings.FitToPage && ws.PrinterSettings.FitToWidth == 1 && ws.PrinterSettings.FitToHeight == 1, "Print setup");
                        Require(ws.Drawings.Count == 0, "Original project drawings");
                    }
                    Require(actual == count, "Missing or stale records");
                    var full = workbook.Workbook.Worksheets["Полный КЖ"];
                    Require(full.Dimension.End.Row == count + 1, "Full journal row count");
                    Require(full.Cells["B2"].Text == records[0].StartPoint && full.Cells["C2"].Text == records[0].EndPoint, "Floor suffix remains");
                    var first = workbook.Workbook.Worksheets["КЖ 1"];
                    Require(first.Cells["AG8"].Formula.Contains("'Полный КЖ'!D2"), "Hidden length is not linked");
                    full.Cells["D2"].Value = 8.75;
                    full.Cells["B2"].Value = "Исправлено вручную";
                    full.Cells["H2"].Value = "Новая марка";
                    full.Cells["E2"].Value = 0;
                    workbook.Workbook.Calculate();
                    Require(first.Cells["AG8"].GetValue<double>() == 8.75, "Manual fractional edit not reflected");
                    Require(first.Cells["I8"].Text == "Исправлено вручную", "Manual text edit not reflected");
                    Require(first.Cells["AQ8"].Text == "Новая марка", "Manual cable edit not reflected");
                    Require(first.Cells["AH8"].GetValue<double>() == 0 && first.Cells["AH8"].Text != "", "Zero hidden as blank");
                    Require(first.Cells["AI8"].Text == "", "Blank rendered as zero");
                }
                Console.WriteLine("PASS: " + count + " records");
            }
            foreach (string name in new[] { "Без засечки", "В ПВХ-канале", "В гибкой трубе", "В жёсткой трубе" })
                Require(CableInstallationLengths.FromTypeName("ARBM_УГО_Засечки : " + name) == CableInstallation.Concealed, "Concealed mapping " + name);
            Require(CableInstallationLengths.FromTypeName("ARBM_УГО_Засечки : В лотке") == CableInstallation.Tray, "Tray mapping");
            try { CableInstallationLengths.FromTypeName("Неизвестно"); throw new Exception("Unknown mapping accepted"); }
            catch (ArgumentException) { }
            var mixed = new List<CableRecord>();
            foreach (var parts in new[] { new CableInstallationLengths(0,10), new CableInstallationLengths(7,3), new CableInstallationLengths(0,0), new CableInstallationLengths(0.1,0.2) })
                mixed.Add(new CableRecord { StartPoint="M2.BTH.2.31(1.7)", EndPoint="M2.ARK.1", StartLevel="2", EndLevel="1", Length="13", InstallationLengths=parts });
            string mixedPath = Path.Combine(args[1], "mixed.xlsx");
            JournalFormExporter.ExportA3(mixedPath, mixed);
            using (var book = new ExcelPackage(new FileInfo(mixedPath)))
            {
                var full = book.Workbook.Worksheets["Полный КЖ"];
                var page = book.Workbook.Worksheets["КЖ 1"];
                for (int r=2;r<=5;r++)
                {
                    Require(full.Cells[r,4].GetValue<double>() + full.Cells[r,7].GetValue<double>() == full.Cells[r,10].GetValue<double>(), "Installation sum mismatch");
                    Require(page.Cells[r+6,33].GetValue<double>() + page.Cells[r+6,39].GetValue<double>() == page.Cells[r+6,53].GetValue<double>(), "Linked sum mismatch");
                    Require(full.Cells[r,5].Text == "" && full.Cells[r,6].Text == "", "Open/riser must stay empty");
                }
                Require(full.Cells["D2"].Text == "" && full.Cells["G2"].GetValue<double>() == 13, "Tray-only route");
                Require(full.Cells["D3"].GetValue<double>() == 9 && full.Cells["G3"].GetValue<double>() == 4, "Mixed route with reserve and rounding");
                Require(full.Cells["D4"].GetValue<double>() == 13 && full.Cells["G4"].Text == "", "No-route default");
                Require(full.Cells["B2"].Text == "M2.BTH.2.31(1.7)", "Device designation damaged");
            }
            foreach (double total in new[] { 0.0, 1.0, 2.2, 13.0, 18.75, 1024.12 })
            {
                var parts = new CableInstallationLengths(7,3).Allocate(total);
                Require(Math.Abs(parts.Concealed + parts.Tray - total) < 1e-9, "Fractional allocation sum");
                Require(parts.Concealed >= 0 && parts.Tray >= 0, "Negative allocation");
            }
            Console.WriteLine("PASS: installation mapping, mixed routes, reserve, sums and floor labels");
            var invalid = new List<CableRecord> { new CableRecord { Length = "invalid" } };
            string existing = Path.Combine(args[1], "existing.txt");
            File.WriteAllText(existing, "keep");
            try { JournalFormExporter.ExportA3(existing, invalid); throw new Exception("Invalid length accepted"); }
            catch (ArgumentException) { Require(File.ReadAllText(existing) == "keep", "Existing file damaged"); }
            string locked = Path.Combine(args[1], "locked.xlsx");
            File.WriteAllText(locked, "keep");
            using (var file = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { JournalFormExporter.ExportA3(locked, new List<CableRecord> { new CableRecord { Length="1" } }); throw new Exception("Locked file accepted"); }
                catch (IOException) { }
            }
            Require(File.ReadAllText(locked)=="keep", "Locked file damaged");
            Console.WriteLine("PASS: invalid lengths and locked files");
            var legacy = new JournalFormExporter(CableJournalForm.AerBim);
            string standard = Path.Combine(args[2], "Installer", "templ_kzh.xlsx");
            Require(legacy.Validate(standard, new TemplateStructure()).IsValid, "Legacy template rejected");
            string legacyNumeric = Path.Combine(args[1], "legacy-length-number.xlsx");
            var sample = new CableRecord { Length = "12,5", ColumnMap = new ExcelColumnMap(), IsFallbackForLength = true };
            legacy.ExportCableRecords(standard, legacyNumeric, new List<CableRecord> { sample }, null, open: false);
            using (var book = new ExcelPackage(new FileInfo(legacyNumeric)))
            {
                var cell = book.Workbook.Worksheets[0].Cells[sample.ColumnMap.LengthColumn + "3"];
                Require(cell.Value is double n && n == 12.5 &&
                    cell.Style.Fill.BackgroundColor.Rgb.EndsWith("FFFF00"), "Legacy journal length is not numeric or flagged on length");
            }
            byte[] previous = File.ReadAllBytes(legacyNumeric);
            string invalidTemplate = Path.Combine(args[1], "invalid.xlsx");
            File.WriteAllText(invalidTemplate, "broken");
            bool failed = false;
            try { legacy.ExportCableRecords(invalidTemplate, legacyNumeric, new List<CableRecord> { sample }, null, open: false); }
            catch (Exception) { failed = true; }
            Require(failed && File.ReadAllBytes(legacyNumeric).SequenceEqual(previous)
                && !Directory.GetFiles(args[1], ".aerbim-*").Any(), "Invalid template damaged existing journal");
            Console.WriteLine("PASS: current-form numeric length, flagged cell and safe failure");
            try { legacy.ExportCableRecords(standard, standard, new List<CableRecord>()); throw new Exception("Template overwrite accepted"); }
            catch (IOException) { }
            Console.WriteLine("PASS: existing template validation and overwrite protection");
            ApsRangeLabels(args[1], standard, legacy);

            var failureType = typeof(CableRecord).Assembly.GetType("PluginForRevit2022.Core.TunnelFailure", true);
            object failure = Activator.CreateInstance(failureType, true);
            failureType.GetProperty("FromDeviceId").SetValue(failure, 31L);
            failureType.GetProperty("ToDeviceId").SetValue(failure, 32L);
            failureType.GetProperty("Reason").SetValue(failure, "from_has_no_reachable_shaft_port");
            var side = failureType.GetProperty("Side");
            side.SetValue(failure, Enum.Parse(side.PropertyType, "From"));
            var partial = new CableRecord
            {
                ColumnMap = new ExcelColumnMap(), StartPoint = "C", EndPoint = "D", Length = "",
                CableType = "Кабель не подобран", CableCategory = "Расч. не определено",
            };
            typeof(CableRecord).GetProperty("RouteFailure", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(partial, failure);
            var sampleLoop = new SouyeLoopSummary { LoopAddress = 11 };
            typeof(SouyeLoopSummary).GetProperty("ControllerName", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(sampleLoop, "Тест СОУЭ");
            var failures = Array.CreateInstance(failureType, 1);
            failures.SetValue(failure, 0);
            typeof(SouyeLoopSummary).GetProperty("RouteFailures", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(sampleLoop, failures);
            string rejected = Path.Combine(args[1], "rejected-partial.xlsx");
            try
            {
                JournalFormExporter.ExportA3(rejected, new List<CableRecord> { partial }, new[] { sampleLoop });
                throw new Exception("Partial A3 was accepted");
            }
            catch (InvalidOperationException e)
            {
                Require(!File.Exists(rejected) && e.Message.Contains("Тест СОУЭ") && e.Message.Contains("линия 11") &&
                    e.Message.Contains("ID 31 → ID 32"), "Partial A3 failed without context or created a file");
            }
            string partialPath = Path.Combine(args[1], "partial-aerbim.xlsx");
            legacy.ExportCableRecords(standard, partialPath, new List<CableRecord> { partial }, null, open: false);
            using (var book = new ExcelPackage(new FileInfo(partialPath)))
            {
                var cell = book.Workbook.Worksheets[0].Cells[partial.ColumnMap.LengthColumn + "3"];
                Require(cell.Value == null && string.IsNullOrEmpty(cell.Formula), "Partial length cell is not truly empty");
                Require(cell.Style.Fill.PatternType == ExcelFillStyle.Solid && cell.Comment != null &&
                    cell.Comment.Text.Contains("подвод шахты недостижим"), "Partial route cause is missing from length cell");
            }
            Console.WriteLine("PASS: partial A3 rejected with line details; AerBIM length empty and reason annotated");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
