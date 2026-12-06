using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using OfficeOpenXml;
using ARBM.CableJournalExporter.Models;

class ReflectionSmoke
{
    static Assembly plugin;
    static string folder;
    static void Check(bool ok, string text) { if (!ok) throw new Exception(text); }
    static object Args(Dictionary<string, object> values) => Activator.CreateInstance(plugin.GetType("PluginForRevit2022.Mcp.McpArgs"), new object[] { values });
    static object Call(string type, string method, params object[] args)
    {
        try { return plugin.GetType("PluginForRevit2022.Core." + type).GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    static Dictionary<string, object> Manage(Dictionary<string, object> values) => (Dictionary<string, object>)Call("ClashReportFileOperations", "Manage", null, "Test", Args(values));
    static int Main(string[] args)
    {
        try
        {
            folder = args[0]; Directory.CreateDirectory(folder);
            plugin = typeof(CableRecord).Assembly;
            var power = plugin.GetType("ARBM.CableJournalExporter.Systems.Souye.SouyeElementParser")
                .GetMethod("ParsePowerText", BindingFlags.NonPublic | BindingFlags.Static);
            Check((double)power.Invoke(null, new object[] { "3 Вт" }) == 3, "SOUE text W");
            Check((double)power.Invoke(null, new object[] { "0,5 кВт" }) == 500, "SOUE text kW");
            Check((double)power.Invoke(null, new object[] { "0.5 KW" }) == 500, "SOUE Latin kW");
            foreach (string invalid in new[] { "100В 3Вт", "3", "3 V", "3 W 5 W" })
                Check(power.Invoke(null, new object[] { invalid }) == null, "Invalid SOUE power accepted: " + invalid);
            var grouping = plugin.GetType("PluginForRevit2022.Core.LineGrouping").GetMethod("TryParse", BindingFlags.NonPublic | BindingFlags.Static);
            object[] ParseGrouping(string text) { var a = new object[] { text, 0, 0 }; return new object[] { grouping.Invoke(null, a), a[1], a[2] }; }
            var parsed = ParseGrouping("СПС_АЛС.01.2");
            Check((bool)parsed[0] && (int)parsed[1] == 1 && (int)parsed[2] == 2, "Grouping 01.2");
            parsed = ParseGrouping("СПС_АЛС.1.2 ");
            Check((bool)parsed[0] && (int)parsed[1] == 1 && (int)parsed[2] == 2, "Grouping with space");
            Check(!(bool)ParseGrouping("АЛС.1")[0], "Grouping with two parts accepted");
            Check(!(bool)ParseGrouping("A.B.x.2")[0], "Grouping with non-numeric controller accepted");
            Check(!(bool)ParseGrouping(null)[0] && !(bool)ParseGrouping("  ")[0], "Empty grouping accepted");
            var sameComments = plugin.GetType("PluginForRevit2022.Core.CommentsKey").GetMethod("Same", BindingFlags.NonPublic | BindingFlags.Static);
            bool Same(string a, string b) => (bool)sameComments.Invoke(null, new object[] { a, b });
            Check(Same(" A ", "a") && Same(null, "") && !Same("A B", "A  B") && !Same("A", "B"), "Comments comparison rule");
            var account = new PluginForRevit2022.Core.MarkingAccount();
            account.Families.Add(new PluginForRevit2022.Core.FamilySetting { Name = "test", Aps = true, Zkps = false });
            var patchType = plugin.GetType("PluginForRevit2022.Core.FamilySettingPatch");
            var patch = Activator.CreateInstance(patchType, true);
            patchType.GetProperty("Name").SetValue(patch, "test");
            patchType.GetProperty("Bco").SetValue(patch, "X");
            patchType.GetMethod("Apply").Invoke(patch, new object[] { account });
            Check(account.Families.Single().Aps && account.Families.Single().Zkps == false &&
                account.Families.Single().Bco == "X", "Partial marking settings lost flags");
            patchType.GetProperty("HasZkps").SetValue(patch, true);
            patchType.GetMethod("Apply").Invoke(patch, new object[] { account });
            Check(account.Families.Single().Zkps == null, "Explicit null did not reset ZKPS");
            ExcelPackage.License.SetNonCommercialPersonal("ARBM");
            string source = Path.Combine(folder, "report.xml");
            File.WriteAllText(source, "<exchange units='m'><clashtest name='Test'><clashresult name='Conflict1' guid='id-1' status='new'/></clashtest></exchange>");
            var update = new Dictionary<string, object> { ["reportPaths"] = new[] { source }, ["action"] = "update", ["key"] = "id-1", ["status"] = "Fixed", ["changes"] = new Dictionary<string, object> { ["comment"] = "done" } };
            var preview = Manage(update);
            Check((bool)preview["dryRun"], "Update default must be dryRun");
            Check(!File.Exists(source + ".aerbim.json") && !Directory.Exists(source + ".aerbim.json.images"), "Preview wrote sidecars/images");
            update["dryRun"] = false; Manage(update);
            var list = Manage(new Dictionary<string, object> { ["reportPaths"] = new[] { source } });
            Check((int)list["total"] == 1, "List count");
            var items = (List<Dictionary<string, object>>)list["items"];
            Check((string)items[0]["status"] == "Fixed" && (string)items[0]["comment"] == "done", "Status/comment not saved");
            Check(!(bool)items[0]["hasScreenshot"], "Screenshot became mandatory");
            string xlsx = Path.Combine(folder, "report.xlsx");
            var export = new Dictionary<string, object> { ["reportPaths"] = new[] { source }, ["action"] = "export", ["savePath"] = xlsx };
            Manage(export); Check(!File.Exists(xlsx), "Export preview wrote a file");
            export["dryRun"] = false; Manage(export); Check(File.Exists(xlsx), "Actual export missing");
            byte[] old = File.ReadAllBytes(xlsx);
            try { Manage(export); throw new Exception("Overwrite without permission"); } catch (IOException) { }
            Check(File.ReadAllBytes(xlsx).SequenceEqual(old), "Existing output damaged");
            update["changes"] = new Dictionary<string, object> { ["comment"] = "" }; Manage(update);
            items = (List<Dictionary<string, object>>)Manage(new Dictionary<string, object> { ["reportPaths"] = new[] { source } })["items"];
            Check((string)items[0]["comment"] == "", "Explicit comment clear failed");
            try { Manage(new Dictionary<string, object> { ["reportPaths"] = new[] { source }, ["action"] = "update", ["key"] = "absent" }); throw new Exception("Unknown clash key accepted"); } catch (ArgumentException) { }
            Check(!Directory.GetFiles(folder, "*.png").Any(), "Optional screenshot unexpectedly created");
            Console.WriteLine("PASS: report MCP list/update/export, dryRun, optional image, overwrite guard and optional-image behaviour");

            var records = new List<CableRecord> { new CableRecord { StartPoint = "A", EndPoint = "B", Length = "10", CableType = "Brand", CableCategory = "Cores", InstallationLengths = new CableInstallationLengths(7, 3) } };
            using (var book = new ExcelPackage())
            {
                var sheet = book.Workbook.Worksheets.Add("Полный КЖ");
                sheet.Cells[2, 2].Value = "A"; sheet.Cells[2, 3].Value = "B"; sheet.Cells[2, 4].Value = 7;
                sheet.Cells[2, 7].Value = 3; sheet.Cells[2, 8].Value = "Brand"; sheet.Cells[2, 9].Value = "Cores"; sheet.Cells[2, 10].Value = 10;
                Dictionary<string, object> Compare(bool aps = false) => (Dictionary<string, object>)Call("JournalReviewOperations", "CompareRows", sheet, records, 0.01, aps);
                Check((bool)Compare()["ok"], "Equal journal rejected");
                const string range = "M2.7.BTH.1.95...98(3.16)";
                records[0].StartPoint = range;
                sheet.Cells[2, 2].Value = "M2.7.BTH.1.95..98(3.16)";
                Check((bool)Compare(aps: true)["ok"], "Legacy APS range Excel label did not match the model");
                Check(!(bool)Compare()["ok"], "Legacy APS normalization affected another system");
                sheet.Cells[2, 2].Value = "M2.7.BTH.1.95..97(3.16)";
                Check(!(bool)Compare(aps: true)["ok"], "Changed range width matched silently");
                var apsPreview = (Dictionary<string, object>)Call("CableJournalOperations", "Row", records[0]);
                Check((string)apsPreview["startPoint"] == range, "MCP preview changed the complete APS range label");
                records[0].StartPoint = "A";
                sheet.Cells[2, 2].Value = "A";
                sheet.Cells[2, 4].Value = 6; Check(!(bool)Compare()["ok"], "Installation difference missed");
                sheet.Cells[2, 4].Value = 7; sheet.Cells[2, 10].Value = "bad"; Check(!(bool)Compare()["ok"], "Invalid numeric length accepted");
                sheet.Cells[2, 10].Value = 10; sheet.Cells[2, 8].Value = "Other"; Check(!(bool)Compare()["ok"], "Cable type difference missed");
                sheet.Cells[2, 8].Value = "Brand"; sheet.Cells[2, 2].Value = "Renamed"; Check((int)Compare()["missingInExcelCount"] == 1, "Renamed device matched silently");
                sheet.Cells[2, 2].Value = "A"; records.Add(new CableRecord { StartPoint = "A", EndPoint = "B", Length = "10" });
                Check(!(bool)Compare()["ok"], "Ambiguous model endpoints matched"); records.RemoveAt(1);
                sheet.Cells[2, 1, 2, 13].Copy(sheet.Cells[3, 1, 3, 13]); Check(!(bool)Compare()["ok"], "Duplicate Excel endpoints missed");
                sheet.Cells[3, 1, 3, 13].Clear(); Check((bool)Compare()["ok"], "Empty formatted row counted as cable");

                var failureType = plugin.GetType("PluginForRevit2022.Core.TunnelFailure", true);
                object failure = Activator.CreateInstance(failureType, true);
                failureType.GetProperty("FromDeviceId").SetValue(failure, 31L);
                failureType.GetProperty("ToDeviceId").SetValue(failure, 32L);
                failureType.GetProperty("Reason").SetValue(failure, "to_has_no_reachable_shaft_port");
                var partial = new CableRecord { StartPoint = "C", EndPoint = "D", Length = "" };
                typeof(CableRecord).GetProperty("RouteFailure", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(partial, failure);
                records.Add(partial);
                var absentPartial = Compare();
                Check((bool)absentPartial["ok"] && (int)absentPartial["notCheckedCount"] == 1, "Missing partial row counted as discrepancy");
                sheet.Cells[3, 2].Value = "C"; sheet.Cells[3, 3].Value = "D";
                var withPartial = Compare();
                Check((bool)withPartial["ok"] && (int)withPartial["notCheckedCount"] == 1, "Blank partial length counted as discrepancy");
                var details = ((List<Dictionary<string, object>>)withPartial["notChecked"])[0];
                Check((string)details["routeStatus"] == "unconfirmed" && details["lengthMeters"] == null &&
                    (long)details["fromDeviceId"] == 31L && (long)details["toDeviceId"] == 32L, "Partial diagnostics lost in MCP");
                var partialPreview = (Dictionary<string, object>)Call("CableJournalOperations", "Row", partial);
                Check((string)partialPreview["routeStatus"] == "unconfirmed" && partialPreview["lengthMeters"] == null &&
                    (string)partialPreview["reason"] == "to_has_no_reachable_shaft_port", "Partial MCP row lost status, null length or reason");
            }
            Console.WriteLine("PASS: journal comparison exact/changed/renamed/duplicate/ambiguous/invalid rows");

            var report = new Dictionary<string, object> { ["ok"] = false, ["checks"] = new[] { new Dictionary<string, object> { ["check"] = "routes", ["issues"] = new[] { new Dictionary<string, object> { ["id"] = 123, ["message"] = "Разрыв" } } } } };
            string json = Path.Combine(folder, "checks.json"), excel = Path.Combine(folder, "checks.xlsx");
            Call("ProjectCheckOperations", "Write", json, report, false);
            Check(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(json)) != null, "Invalid check JSON");
            Call("ProjectCheckOperations", "Write", excel, report, false);
            using (var book = new ExcelPackage(new FileInfo(excel))) Check(book.Workbook.Worksheets["Проверки"].Cells.Any(c => c.Text == "123"), "Element ID lost in check Excel");
            try { Call("DiagnosticFiles", "Target", json, ".json", false); throw new Exception("Existing target accepted"); } catch (IOException) { }
            try { Call("DiagnosticFiles", "Target", Path.Combine(folder, "file.txt"), ".json", false); throw new Exception("Wrong extension accepted"); } catch (ArgumentException) { }
            string csv = Path.Combine(folder, "guarded.csv");
            byte[] baseline = new byte[] { 1, 2, 3 };
            File.WriteAllBytes(csv, baseline);
            try { Call("DiagnosticFiles", "ExportTarget", csv, "path", false, new[] { ".csv", ".txt" }); throw new Exception("Existing CSV accepted"); } catch (IOException) { }
            try { Call("DiagnosticFiles", "WriteAtomic", csv, new byte[] { 5 }, false); throw new Exception("Late overwrite accepted"); } catch (IOException) { }
            Check(File.ReadAllBytes(csv).SequenceEqual(baseline), "Unapproved overwrite altered target");
            Check((string)Call("DiagnosticFiles", "ExportTarget", csv, "path", true, new[] { ".csv", ".txt" }) == csv, "Allowed CSV rejected");
            Call("DiagnosticFiles", "WriteAtomic", csv, new byte[] { 6 }, true);
            Check(File.ReadAllBytes(csv).SequenceEqual(new byte[] { 6 }), "Atomic replacement failed");
            try { Call("DiagnosticFiles", "ExportTarget", Path.Combine(folder, "absent", "file.csv"), "path", false, new[] { ".csv" }); throw new Exception("Missing folder accepted"); } catch (DirectoryNotFoundException) { }
            Check(!Directory.GetFiles(folder, ".aerbim-*").Any(), "Temporary file leaked");
            Console.WriteLine("PASS: file export validation, late overwrite rejection and atomic replacement");
            Console.WriteLine("PASS: combined check JSON/XLSX retain IDs and protect output files");
            Console.WriteLine("Output: " + folder);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
