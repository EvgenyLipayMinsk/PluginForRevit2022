using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>
    /// На время записи соединений отключает расчёты систем пожаротушения (CalculationLevel = None)
    /// и возвращает прежние значения в конце, внутри той же группы транзакций.
    /// На большой системе Revit пересчитывает её при каждой регенерации и фиксации, это секунды на соединение.
    /// </summary>
    internal sealed class SystemCalculationPause
    {
        private static readonly HashSet<MEPSystemClassification> FireClasses = new HashSet<MEPSystemClassification>
        {
            MEPSystemClassification.FireProtectWet, MEPSystemClassification.FireProtectDry,
            MEPSystemClassification.FireProtectPreaction, MEPSystemClassification.FireProtectOther,
        };

        private readonly Document _doc;
        private readonly string _name;
        private readonly List<string> _warnings;
        private readonly Dictionary<ElementId, SystemCalculationLevel> _saved;

        private SystemCalculationPause(Document doc, string name, List<string> warnings, Dictionary<ElementId, SystemCalculationLevel> saved)
        {
            _doc = doc;
            _name = name;
            _warnings = warnings;
            _saved = saved;
        }

        internal static SystemCalculationPause Begin(Document doc, string transactionName, List<string> warnings)
        {
            var saved = new Dictionary<ElementId, SystemCalculationLevel>();
            try
            {
                var types = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>()
                    .Where(x => FireClasses.Contains(x.SystemClassification) && x.CalculationLevel != SystemCalculationLevel.None)
                    .ToList();
                if (types.Count == 0)
                {
                    var levels = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>()
                        .Where(x => FireClasses.Contains(x.SystemClassification))
                        .GroupBy(x => x.CalculationLevel).Select(g => $"{g.Key}: {g.Count()}");
                    PluginLog.Info("connect_pipes.calculation", "Расчёты не меняются, типы систем пожаротушения: " + string.Join(", ", levels));
                    return new SystemCalculationPause(doc, transactionName, warnings, saved);
                }
                var locked = new HashSet<string>(ModelEditAccess.Check(doc, types.Select(x => x.Id)));
                if (locked.Count > 0)
                {
                    // Занятые другим пользователем типы не трогаем: запись пойдёт медленнее, но без ошибок доступа.
                    types = types.Where(x => ModelEditAccess.Check(doc, new[] { x.Id }).Count == 0).ToList();
                    warnings.Add("Расчёты части систем не отключены на время записи: типы систем заняты. Запись может идти медленнее.");
                }
                if (types.Count == 0) return new SystemCalculationPause(doc, transactionName, warnings, saved);
                using (var transaction = ModelTransaction.Start(doc, transactionName + ": пауза расчётов систем"))
                {
                    foreach (var type in types)
                    {
                        saved[type.Id] = type.CalculationLevel;
                        type.CalculationLevel = SystemCalculationLevel.None;
                    }
                    transaction.Commit();
                }
                PluginLog.Info("connect_pipes.calculation", $"Расчёты отключены на время записи у типов систем: {saved.Count}.");
            }
            catch (Exception ex)
            {
                // Пауза только ускоряет запись: без неё соединения строятся так же.
                saved.Clear();
                PluginLog.Error("connect_pipes.calculation", ex, "Не удалось отключить расчёты систем.");
                warnings.Add("Не удалось отключить расчёты систем на время записи: " + ex.Message);
            }
            return new SystemCalculationPause(doc, transactionName, warnings, saved);
        }

        internal void End()
        {
            if (_saved.Count == 0) return;
            try
            {
                using (var transaction = ModelTransaction.Start(_doc, _name + ": возврат расчётов систем"))
                {
                    foreach (var pair in _saved)
                        if (_doc.GetElement(pair.Key) is PipingSystemType type) type.CalculationLevel = pair.Value;
                    transaction.Commit();
                }
                _saved.Clear();
            }
            catch (Exception ex)
            {
                PluginLog.Error("connect_pipes.calculation", ex, "Не удалось вернуть расчёты систем.");
                // Без возврата группа не должна сохраниться с отключёнными расчётами.
                throw new InvalidOperationException("Не удалось вернуть прежний уровень расчётов систем: " + ex.Message, ex);
            }
        }
    }
}
