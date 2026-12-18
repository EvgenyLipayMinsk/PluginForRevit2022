using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using PluginForRevit2022.Core;
using PluginForRevit2022.Core.Piping;
using PluginForRevit2022.UI;

namespace PluginForRevit2022
{
    /// <summary>Отбор трубопроводных элементов при выборе рамкой.</summary>
    internal sealed class PipelineSelectionFilter : ISelectionFilter
    {
        private static readonly BuiltInCategory[] Categories =
        {
            BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory,
            BuiltInCategory.OST_Sprinklers, BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_PlumbingFixtures,
        };

        public bool AllowElement(Element element) => Categories.Any(c => PipeGeometry.IsCategory(element, c));
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    /// <summary>Общий порядок кнопок панели «Трубопроводы»: выделение → настройки → расчёт → предпросмотр → запись.</summary>
    internal static class PipelineCommands
    {
        internal const string Title = "Трубопроводы";

        /// <summary>Текущее выделение или выбор рамкой. Отмена выбора бросает OperationCanceledException.</summary>
        internal static ICollection<ElementId> Selection(UIDocument ui, string prompt)
        {
            var filter = new PipelineSelectionFilter();
            var current = ui.Selection.GetElementIds().Where(id => filter.AllowElement(ui.Document.GetElement(id))).ToList();
            if (current.Count > 0) return current;
            IList<Reference> picked = ui.Selection.PickObjects(ObjectType.Element, filter, prompt);
            var ids = picked.Select(r => r.ElementId).Distinct().ToList();
            ui.Selection.SetElementIds(ids);
            return ids;
        }

        /// <summary>Настройки проекта или умолчания; если тип трубы не подобрать, открывает настройки.</summary>
        internal static PipeConnectionSettings Settings(UIApplication app, ICollection<ElementId> selection, List<string> notes, out bool stored)
        {
            Document doc = app.ActiveUIDocument.Document;
            PipeConnectionSettings settings;
            string fix;
            try
            {
                settings = PipeConnectionSettingsStore.Effective(doc, selection, out stored, notes, out fix);
            }
            catch (InvalidOperationException ex)
            {
                stored = false;
                PluginLog.Warn("pipe-settings.read", ex.Message);
                TaskDialog.Show(Title, ex.Message);
                return null;
            }
            if (fix == null) return settings;
            var window = new PipeConnectionSettingsWindow(doc, settings, app.MainWindowHandle, fix,
                "Тип трубы для новых элементов не подобран: в проекте нет типа с «(врезка)» в имени, а в выделении нет труб. Выберите тип и сохраните.");
            if (window.ShowDialog() != true) return null;
            stored = true;
            return window.Result;
        }

        internal static void ViewNotes(View view, List<string> notes)
        {
            if (view != null && view.IsTemporaryHideIsolateActive())
                notes.Add("На виде включено временное скрытие или изоляция. Скрытые элементы всё равно учитываются как препятствия.");
        }

        /// <summary>Проверка маршрутизации: без отводов и тройников соединения не построить.</summary>
        internal static string RoutingProblem(Document doc, string typeName)
        {
            PipeType type = PipeConnectionSettingsStore.FindPipeType(doc, typeName);
            if (type == null) return $"Тип трубы «{typeName}» не найден.";
            RoutingInfo routing = PipeConnectionPlanner.RoutingOf(type);
            var missing = new List<string>();
            if (!routing.Elbow) missing.Add("отвод");
            if (!routing.Junction) missing.Add("тройник или врезка");
            return missing.Count == 0 ? null :
                $"В настройках маршрутизации типа «{type.Name}» нет: {string.Join(", ", missing)}. Добавьте их в типе трубы или выберите другой тип в настройках соединения.";
        }

        /// <summary>
        /// Расчёт, предпросмотр и запись. prepare строит план по настройкам; при смене типа или настроек в окне план считается заново.
        /// Возвращает итог записи или null при отмене.
        /// </summary>
        internal static Result Run(UIApplication app, ICollection<ElementId> selection, bool sprinklers, string transactionName,
            Func<PipeConnectionSettings, ConnectionRun> prepare, ref string message)
        {
            UIDocument ui = app.ActiveUIDocument;
            Document doc = ui.Document;
            var notes = new List<string>();
            PipeConnectionSettings settings = Settings(app, selection, notes, out bool stored);
            if (settings == null) return Result.Cancelled;
            ViewNotes(doc.ActiveView, notes);
            if (!stored) notes.Add("Настройки соединения ещё не сохранены в проекте: используются значения по умолчанию. Они сохранятся при записи.");

            while (true)
            {
                string routing = RoutingProblem(doc, settings.PipeType);
                if (routing != null)
                {
                    if (!SessionWindows.Confirm("pipelines", Title, routing + "\n\nОткрыть настройки соединения?", true)) return Result.Cancelled;
                    if (!EditSettings(app, ref settings, nameof(PipeConnectionSettings.PipeType), null)) return Result.Cancelled;
                    stored = true;
                    continue;
                }

                ConnectionRun run;
                try
                {
                    run = prepare(settings);
                }
                catch (ArgumentException ex)
                {
                    // Неверное значение настройки (рабочий набор, тип трубы и т. п.): предложить исправить.
                    PluginLog.Warn("pipelines.prepare", ex.Message);
                    if (!SessionWindows.Confirm("pipelines", Title, ex.Message + "\n\nОткрыть настройки соединения?", true)) return Result.Cancelled;
                    if (!EditSettings(app, ref settings, "", null)) return Result.Cancelled;
                    stored = true;
                    continue;
                }
                if (run.Stop != null)
                {
                    string text = PipeConnectionOperations.StopText(run.Stop);
                    if (run.Stop.ContainsKey("needsSelection"))
                    {
                        TaskDialog.Show(Title, text + "\nВыделите меньший участок и запустите снова.");
                        return Result.Cancelled;
                    }
                    if (!SessionWindows.Confirm("pipelines", Title, text + "\n\nОткрыть настройки соединения?", true)) return Result.Cancelled;
                    if (!EditSettings(app, ref settings, nameof(PipeConnectionSettings.PipeType), null)) return Result.Cancelled;
                    stored = true;
                    continue;
                }

                Dictionary<string, object> preview = PipeConnectionOperations.Complete(run, dryRun: true);
                if (!settings.ShowPreview)
                    return Write(app, run, null, null, settings, stored, transactionName, ref message);

                var window = new PipeConnectionPreviewWindow(ui, transactionName.Replace("AerBIM: ", ""), preview, sprinklers, settings.PipeType, notes, app.MainWindowHandle);
                window.ShowDialog();
                notes.RemoveAll(x => x.StartsWith("Тип трубы подобран", StringComparison.Ordinal));
                switch (window.Choice)
                {
                    case PreviewChoice.Write:
                        return Write(app, run, window.Shown, window.Excluded, settings, stored, transactionName, ref message);
                    case PreviewChoice.Recalculate when window.SettingToEdit != null:
                        if (EditSettings(app, ref settings, window.SettingToEdit, null)) stored = true;
                        continue;
                    case PreviewChoice.Recalculate:
                        settings.PipeType = window.PipeType;
                        continue;
                    default:
                        return Result.Cancelled;
                }
            }
        }

        internal static bool EditSettings(UIApplication app, ref PipeConnectionSettings settings, string focus, string note)
        {
            var window = new PipeConnectionSettingsWindow(app.ActiveUIDocument.Document, settings, app.MainWindowHandle, focus == "" ? null : focus, note);
            if (window.ShowDialog() != true) return false;
            settings = window.Result;
            return true;
        }

        private static Result Write(UIApplication app, ConnectionRun run, ISet<string> shown, ISet<string> excluded, PipeConnectionSettings settings, bool stored,
            string transactionName, ref string message)
        {
            Document doc = run.Doc;
            Dictionary<string, object> result;
            using (var group = new TransactionGroup(doc, transactionName))
            {
                RevitTransactions.Start(group);
                try
                {
                    if (!stored) PipeConnectionSettingsStore.Write(doc, settings);
                    result = PipeConnectionOperations.Commit(run, shown, excluded);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is Autodesk.Revit.Exceptions.ApplicationException)
                {
                    group.RollBack();
                    PluginLog.Warn("pipelines.write", ex.Message);
                    TaskDialog.Show(Title, "Запись отменена, модель не изменена.\n" + ex.Message);
                    message = ex.Message;
                    return Result.Failed;
                }
                if (result.ContainsKey("error"))
                {
                    group.RollBack();
                    TaskDialog.Show(Title, "Запись отменена, модель не изменена.\n" + result["error"]);
                    message = Convert.ToString(result["error"]);
                    return Result.Failed;
                }
                RevitTransactions.AssimilateOrThrow(group);
            }
            Report(run.UiDoc, result);
            message = Convert.ToString(result["summary"]);
            return Result.Succeeded;
        }

        internal static void Report(UIDocument ui, Dictionary<string, object> raw)
        {
            Dictionary<string, object> result = PipePreviewRows.Plain(raw);
            var created = result.TryGetValue("newElements", out object n) && n is System.Collections.IEnumerable list
                ? list.Cast<object>().Select(x => Convert.ToInt64(x)).ToList() : new List<long>();
            var rows = PipePreviewRows.Build(raw, true).Where(r => r.Order == 2).ToList();
            int highlighted = result.TryGetValue("highlighted", out object h) ? Convert.ToInt32(h) : 0;
            string text = Convert.ToString(result["summary"]);
            if (highlighted > 0) text += $"\nКоллизии подсвечены красным: {highlighted}. Проверьте эти места; цвет снимает «Проверить и перестроить» после исправления.";
            if (rows.Count > 0)
                text += "\n\nПропущено:\n" + string.Join("\n", rows.GroupBy(r => r.Text).Select(g => $"• {g.Key}: {g.Count()}"));
            if (result.TryGetValue("warnings", out object w) && w is System.Collections.IEnumerable warnings)
                foreach (string warning in warnings.OfType<string>().Where(x =>
                    new[] { PipeConnectionOperations.MissingPrefix, PipeNetworkScope.OtherWorksetsPrefix, PipeNetworkScope.MissingWorksetsPrefix }
                        .Any(prefix => x.StartsWith(prefix, StringComparison.Ordinal))))
                    text += "\n\n" + warning;
            if (result.TryGetValue("systemChanges", out object sc) && sc is System.Collections.IEnumerable changes)
            {
                var lines = changes.OfType<Dictionary<string, object>>().Select(x =>
                    $"{Convert.ToString(x["from"])} → {Convert.ToString(x["to"])}, элементов {Convert.ToString(x["count"])}" +
                    (x.TryGetValue("outsideSelection", out object outside) && outside is bool o && o ? " (часть не выделена)" : "")).ToList();
                if (lines.Count > 0) text += "\n\nИзменён тип системы: " + string.Join("; ", lines) + ".";
            }
            if (created.Count > 0)
            {
                try { ui.Selection.SetElementIds(created.Select(RevitIds.ToElementId).Where(id => ui.Document.GetElement(id) != null).ToList()); }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex) { PluginLog.Warn("pipelines.select-created", ex.Message); }
                text += "\n\nНовые элементы выделены.";
            }
            TaskDialog.Show(Title, text);
        }
    }

    public class CmdConnectPipes : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication app = commandData.Application;
            UIDocument ui = app.ActiveUIDocument;
            var selection = PipelineCommands.Selection(ui, "Выберите трубы и детали, которые нужно соединить, и нажмите «Готово»");
            return PipelineCommands.Run(app, selection, false, "AerBIM: Соединить трубы",
                s => PipeConnectionOperations.PreparePipes(ui, null, null, s.PipeType, s.PipeParams(), s.ClashOptions(),
                    s.TimeLimitSec, false, s.MaxElements, selection, s.WorksetList()), ref message);
        }
    }

    public class CmdConnectSprinklers : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication app = commandData.Application;
            UIDocument ui = app.ActiveUIDocument;
            var selection = PipelineCommands.Selection(ui, "Выберите оросители (и при необходимости трубу-цель) и нажмите «Готово»");
            if (!selection.Any(id => PipeConnectionRebuild.IsSprinkler(ui.Document.GetElement(id))))
            {
                TaskDialog.Show(PipelineCommands.Title, "В выделении нет оросителей. Выделите оросители и, если нужно, трубу, к которой их подключить.");
                return Result.Cancelled;
            }
            return PipelineCommands.Run(app, selection, true, "AerBIM: Подключить оросители",
                s => PipeConnectionOperations.PrepareSprinklers(ui, null, null, s.PipeType, s.SprinklerParams(), s.ClashOptions(),
                    s.TimeLimitSec, false, s.MaxElements, selection, s.WorksetList()), ref message);
        }
    }

    public class CmdCheckRebuild : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication app = commandData.Application;
            UIDocument ui = app.ActiveUIDocument;
            Document doc = ui.Document;
            var selection = PipelineCommands.Selection(ui, "Выберите соединение (трубы и детали) для проверки и нажмите «Готово»");
            var notes = new List<string>();
            PipeConnectionSettings settings = PipelineCommands.Settings(app, selection, notes, out bool stored);
            if (settings == null) return Result.Cancelled;

            RebuildCheck check = PipeConnectionRebuild.Check(doc, selection, settings.MainMinDnMm, settings.TimeLimitSec);
            if (check.Connection.Count == 0)
            {
                TaskDialog.Show(PipelineCommands.Title, "В выделении нет труб и деталей соединения: оросители и магистрали не перестраиваются.");
                return Result.Cancelled;
            }
            if (doc.ActiveView != null)
            {
                try
                {
                    var (_, cleared) = PipeConnectionRebuild.Highlight(doc, doc.ActiveView, check);
                    if (cleared > 0) check.Warnings.Add($"Подсветка снята с исправленных элементов: {cleared}.");
                }
                catch (InvalidOperationException ex) { PluginLog.Warn("pipe-check.highlight", ex.Message); check.Warnings.Add(ex.Message); }
            }
            var window = new PipeClashCheckWindow(ui, check, app.MainWindowHandle);
            if (window.ShowDialog() != true || !window.Rebuild) return Result.Succeeded;

            using (var group = new TransactionGroup(doc, "AerBIM: Перестроить соединение"))
            {
                RevitTransactions.Start(group);
                ConnectionRun run;
                try
                {
                    run = PipeConnectionRebuild.Detach(ui, check, settings, settings.PipeType);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is Autodesk.Revit.Exceptions.ApplicationException)
                {
                    group.RollBack();
                    PluginLog.Warn("pipe-rebuild.detach", ex.Message);
                    TaskDialog.Show(PipelineCommands.Title, "Перестройка не выполнена, соединение не тронуто.\n" + ex.Message);
                    return Result.Failed;
                }
                if (run.Stop != null || run.Plan.Actions.Count == 0)
                {
                    group.RollBack();
                    string why = run.Stop != null ? PipeConnectionOperations.StopText(run.Stop) : "Обход не найден.";
                    TaskDialog.Show(PipelineCommands.Title, why + " Соединение не тронуто.");
                    return Result.Cancelled;
                }
                Dictionary<string, object> preview = PipeConnectionOperations.Complete(run, dryRun: true);
                var previewWindow = new PipeConnectionPreviewWindow(ui, "Перестроить соединение", preview, check.Sprinklers.Count > 0,
                    settings.PipeType, notes.Concat(new[] { "Старое соединение уже снято. «Отмена» вернёт его без изменений." }), app.MainWindowHandle, "Перестроить");
                previewWindow.ShowDialog();
                if (previewWindow.Choice != PreviewChoice.Write)
                {
                    group.RollBack();
                    if (previewWindow.Choice == PreviewChoice.Recalculate)
                        TaskDialog.Show(PipelineCommands.Title, "Соединение не тронуто. Измените настройки кнопкой «Настройки соединения» и запустите перестройку снова.");
                    return Result.Cancelled;
                }
                Dictionary<string, object> result;
                try
                {
                    if (!stored) PipeConnectionSettingsStore.Write(doc, settings);
                    result = PipeConnectionOperations.Commit(run, previewWindow.Shown, previewWindow.Excluded);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is Autodesk.Revit.Exceptions.ApplicationException)
                {
                    group.RollBack();
                    PluginLog.Warn("pipe-rebuild.write", ex.Message);
                    TaskDialog.Show(PipelineCommands.Title, "Перестройка отменена, соединение не тронуто.\n" + ex.Message);
                    message = ex.Message;
                    return Result.Failed;
                }
                if (result.ContainsKey("error"))
                {
                    group.RollBack();
                    TaskDialog.Show(PipelineCommands.Title, "Перестройка отменена, соединение не тронуто.\n" + result["error"]);
                    message = Convert.ToString(result["error"]);
                    return Result.Failed;
                }
                RevitTransactions.AssimilateOrThrow(group);
                PipelineCommands.Report(ui, result);
                message = Convert.ToString(result["summary"]);
                return Result.Succeeded;
            }
        }
    }

    public class CmdConnectionSettings : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication app = commandData.Application;
            Document doc = app.ActiveUIDocument.Document;
            var notes = new List<string>();
            PipeConnectionSettings settings;
            bool stored;
            string fix;
            try
            {
                settings = PipeConnectionSettingsStore.Effective(doc, app.ActiveUIDocument.Selection.GetElementIds(), out stored, notes, out fix);
            }
            catch (InvalidOperationException ex)
            {
                PluginLog.Warn("pipe-settings.read", ex.Message);
                TaskDialog.Show(PipelineCommands.Title, ex.Message);
                return Result.Failed;
            }
            string note = stored ? null : "Настройки ещё не сохранены в проекте. Показаны значения по умолчанию" +
                (notes.Count > 0 ? ". " + string.Join(" ", notes) : ".");
            return PipelineCommands.EditSettings(app, ref settings, fix, note) ? Result.Succeeded : Result.Cancelled;
        }
    }

    [Transaction(TransactionMode.Manual)] public class GuardConnectPipes : GuardedCommand<CmdConnectPipes> { }
    [Transaction(TransactionMode.Manual)] public class GuardConnectSprinklers : GuardedCommand<CmdConnectSprinklers> { }
    [Transaction(TransactionMode.Manual)] public class GuardCheckRebuild : GuardedCommand<CmdCheckRebuild> { }
    [Transaction(TransactionMode.Manual)] public class GuardConnectionSettings : GuardedCommand<CmdConnectionSettings> { }
}
