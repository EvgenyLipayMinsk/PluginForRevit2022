using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Plumbing;
using PluginForRevit2022.Core.Clashes;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>Правило по «Комментариям» оросителя: какой режим подключения ему дать.</summary>
    internal sealed class SprinklerModeRule
    {
        public string Comment { get; set; }
        /// <summary>auto, own_tap или row.</summary>
        public string Mode { get; set; } = "auto";
    }

    /// <summary>
    /// Настройки кнопок панели «Трубопроводы». Значения по умолчанию совпадают с умолчаниями MCP connect_pipes / connect_sprinklers.
    /// Хранятся в проекте (Extensible Storage), общие для всех участников совместной работы.
    /// </summary>
    internal sealed class PipeConnectionSettings
    {
        // Основные
        public string PipeType { get; set; }
        public bool ShowPreview { get; set; } = true;
        /// <summary>
        /// Рабочие наборы, трубы и оросители которых соединяются (имена); пусто — все. Коллизии проверяются со всей моделью.
        /// </summary>
        public List<string> Worksets { get; set; } = new List<string>();
        /// <summary>
        /// Параметр экземпляра, по значению которого определяется система труб (и подбирается труба для оросителя); пусто — не сравнивать.
        /// Равные непустые значения — одна система, разные непустые — разные; при пустом значении решает тип системы.
        /// </summary>
        public string MatchParameter { get; set; } = "Комментарии";
        public double SearchMm { get; set; } = 1500;
        public double SprinklerSearchMm { get; set; } = 1500;
        public int MaxConnections { get; set; } = 100;
        public int MaxElements { get; set; } = OperationBudget.DefaultMaxElements;
        public double TimeLimitSec { get; set; } = OperationBudget.DefaultTimeLimitSec;

        // Соединение труб
        public double PipeGapMm { get; set; } = 300;
        public double CornerMaxMm { get; set; } = 1000;
        public double LevelToleranceMm { get; set; } = 10;
        public double JogMaxMm { get; set; } = 300;
        public double StubMaxMm { get; set; } = 300;
        public double HeightMaxMm { get; set; } = 1500;

        // Оросители
        public string ConnectMode { get; set; } = "auto";
        public List<SprinklerModeRule> CommentRules { get; set; } = new List<SprinklerModeRule>();
        /// <summary>В окне кнопки предпросмотр и есть подтверждение расстановки, поэтому свои ветки разрешены по умолчанию.</summary>
        public bool ConfirmBranches { get; set; } = true;
        public double AlignToleranceMm { get; set; } = 50;
        public double OffsetMaxMm { get; set; } = 600;
        public double ShiftMaxMm { get; set; } = 150;
        public double OwnTapMaxMm { get; set; } = 600;
        public double MainMinDnMm { get; set; } = 80;
        public double BranchDnMm { get; set; } = 25;
        public double CapTailMm { get; set; } = 100;
        public string TapMode { get; set; } = "perpendicular";
        public double BranchLegMinMm { get; set; } = 200;
        public double BranchRiseMinMm { get; set; } = 60;
        public double UprightDropMm { get; set; } = 150;
        public double SlantMaxDeg { get; set; } = 15;
        public double RowToleranceMm { get; set; } = 50;
        public double RowGapMaxMm { get; set; } = 4000;
        public double RowHeightMaxMm { get; set; } = 1500;

        // Запись
        public bool AvoidClashes { get; set; } = true;
        public bool Highlight { get; set; } = true;

        public PipeConnectionSettings Clone() =>
            PipeConnectionSettingsStore.Serializer().Deserialize<PipeConnectionSettings>(PipeConnectionSettingsStore.Serializer().Serialize(this));

        /// <summary>Имена рабочих наборов без пустых и повторов; пустой список — без ограничения.</summary>
        public List<string> WorksetList() => (Worksets ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Параметр совпадения без пробелов; пустая строка — «Не сравнивать».</summary>
        public string MatchParameterName() => (MatchParameter ?? "").Trim();

        public ClashExecutionOptions ClashOptions() => new ClashExecutionOptions { AvoidClashes = AvoidClashes, Highlight = Highlight };

        public PipeConnectParams PipeParams() => new PipeConnectParams
        {
            PipeGapMm = PipeGapMm, CornerMaxMm = CornerMaxMm, LevelToleranceMm = LevelToleranceMm, JogMaxMm = JogMaxMm,
            HeightMaxMm = HeightMaxMm, MaxConnections = MaxConnections, MatchParameter = MatchParameterName(),
            // Тройник в магистраль вне выделения разрешён, только если проектировщик увидит его в предпросмотре.
            AllowUnselectedMain = ShowPreview,
        };

        public SprinklerConnectParams SprinklerParams()
        {
            var p = new SprinklerConnectParams
            {
                SearchMm = SprinklerSearchMm, AlignMm = AlignToleranceMm, ShiftMaxMm = ShiftMaxMm, StubMaxMm = StubMaxMm,
                MainMinDnMm = MainMinDnMm, BranchDnMm = BranchDnMm, CapTailMm = CapTailMm, HeightMaxMm = HeightMaxMm,
                UprightDropMm = UprightDropMm, BranchRiseMinMm = BranchRiseMinMm, BranchLegMinMm = BranchLegMinMm,
                OffsetMaxMm = OffsetMaxMm, SlantMaxDeg = SlantMaxDeg, OwnTapMaxMm = OwnTapMaxMm,
                TapMode = TapMode,
                ConfirmBranches = ConfirmBranches, RowToleranceMm = RowToleranceMm, RowGapMaxMm = RowGapMaxMm,
                RowHeightMaxMm = RowHeightMaxMm, MaxConnections = MaxConnections, ConnectMode = ConnectMode ?? "auto",
                MatchParameters = MatchParameterName().Length == 0 ? new List<string>() : new List<string> { MatchParameterName() },
                // Несовпадение параметра показывается в предпросмотре с неотмеченной галочкой; без предпросмотра не записывается.
                RuleMismatchInPlan = ShowPreview,
            };
            var rules = (CommentRules ?? new List<SprinklerModeRule>())
                .Where(r => !string.IsNullOrWhiteSpace(r.Comment))
                .GroupBy(r => SprinklerTargetRules.Normalize(r.Comment))
                .ToDictionary(g => g.Key, g => g.Last().Mode);
            if (rules.Count > 0)
                p.ModeOf = sprinkler =>
                {
                    string comment = SprinklerTargetRules.Normalize(RevitText.ValueText(
                        sprinkler.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)));
                    return comment.Length > 0 && rules.TryGetValue(comment, out string mode) ? mode : null;
                };
            return p;
        }

        /// <summary>Проверяет значения перед сохранением; сообщение указывает поле.</summary>
        public void Validate()
        {
            void Distance(double value, string field)
            {
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) throw new ArgumentException($"«{field}»: нужно неотрицательное число.");
            }
            Distance(SearchMm, "Радиус поиска"); Distance(SprinklerSearchMm, "Радиус поиска оросителей");
            Distance(PipeGapMm, "Зазор соосных труб"); Distance(CornerMaxMm, "Несоединённый угол");
            Distance(LevelToleranceMm, "Допуск по отметке"); Distance(JogMaxMm, "Параллельный сдвиг");
            Distance(StubMaxMm, "Патрубок с заглушкой"); Distance(HeightMaxMm, "Наибольшая высота стояка");
            Distance(AlignToleranceMm, "Отклонение от оси"); Distance(OffsetMaxMm, "Вынос оросителя");
            Distance(ShiftMaxMm, "Сдвиг ветки"); Distance(OwnTapMaxMm, "Своя врезка рядом с магистралью");
            Distance(MainMinDnMm, "Ду магистрали"); Distance(BranchDnMm, "Ду ветки"); Distance(CapTailMm, "Хвост под заглушку");
            Distance(BranchLegMinMm, "Прямой участок до поворота"); Distance(BranchRiseMinMm, "Зазор над оросителем");
            Distance(UprightDropMm, "Ветка под оросителем «вверх»"); Distance(RowToleranceMm, "Допуск оси ряда");
            Distance(RowGapMaxMm, "Шаг ряда"); Distance(RowHeightMaxMm, "Разброс высот ряда");
            if (SlantMaxDeg < 0 || SlantMaxDeg > 45) throw new ArgumentException("«Косая врезка»: угол от 0 до 45°.");
            if (MaxConnections < 1) throw new ArgumentException("«Наибольшее число соединений»: не меньше 1.");
            if (MaxElements < 1) throw new ArgumentException("«Наибольшее число элементов»: не меньше 1.");
            if (!(TimeLimitSec > 0)) throw new ArgumentException("«Предел времени»: больше 0 секунд.");
            if (TapMode != "perpendicular" && TapMode != "along_row") throw new ArgumentException("«Направление врезки»: perpendicular или along_row.");
            foreach (string mode in new[] { ConnectMode }.Concat((CommentRules ?? new List<SprinklerModeRule>()).Select(r => r.Mode)))
                if (mode != "auto" && mode != "own_tap" && mode != "row") throw new ArgumentException($"Режим подключения «{mode}»: auto, own_tap или row.");
        }
    }

    internal static class PipeConnectionSettingsStore
    {
        private static readonly Guid SchemaId = new Guid("3C9F4B6E-21D8-4A57-8E0C-7B5D2F19A604");
        private const string SchemaName = "AerBIMPipeConnectionSettings";
        /// <summary>Версия формата JSON. При изменении полей добавить миграцию в Read.</summary>
        internal const int FormatVersion = 1;

        internal static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        /// <summary>
        /// Разбор сохранённого JSON. Лишние ключи старых версий (Systems, TapType) игнорируются; отсутствующие списки становятся пустыми,
        /// пустой MatchParameter означает «Не сравнивать».
        /// </summary>
        internal static PipeConnectionSettings Parse(string json)
        {
            var settings = Serializer().Deserialize<PipeConnectionSettings>(json) ?? new PipeConnectionSettings();
            settings.CommentRules = settings.CommentRules ?? new List<SprinklerModeRule>();
            settings.Worksets = settings.Worksets ?? new List<string>();
            settings.MatchParameter = (settings.MatchParameter ?? "").Trim();
            return settings;
        }

        private static List<(DataStorage Storage, Entity Entity)> Entries(Document doc)
        {
            Schema schema = Schema.Lookup(SchemaId);
            if (schema == null || doc == null || doc.IsFamilyDocument) return new List<(DataStorage, Entity)>();
            return new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>()
                .Select(s => (Storage: s, Entity: s.GetEntity(schema))).Where(x => x.Entity.IsValid()).ToList();
        }

        /// <summary>Настройки проекта; null, если их ещё не сохраняли.</summary>
        internal static PipeConnectionSettings Read(Document doc)
        {
            var entries = Entries(doc);
            if (entries.Count == 0) return null;
            var entry = entries.OrderBy(e => RevitIds.IdOf(e.Storage.Id)).First();
            if (entries.Count > 1)
                PluginLog.Warn("pipe-settings.duplicate", "Несколько записей настроек соединения, берётся " + RevitIds.IdOf(entry.Storage.Id));
            int version = entry.Entity.Get<int>("Version");
            if (version > FormatVersion)
                throw new InvalidOperationException($"Настройки соединения записаны более новой версией плагина (формат {version}). Обновите плагин.");
            try
            {
                return Parse(entry.Entity.Get<string>("Settings"));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException)
            {
                throw new InvalidOperationException($"Настройки соединения (ID {RevitIds.IdOf(entry.Storage.Id)}) повреждены: {ex.Message}");
            }
        }

        /// <summary>Пишет настройки в проект. Вызывается внутри уже открытой транзакции или открывает свою.</summary>
        internal static void Write(Document doc, PipeConnectionSettings settings)
        {
            if (doc == null || doc.IsFamilyDocument) throw new InvalidOperationException("Откройте проект Revit.");
            if (doc.IsReadOnly) throw new InvalidOperationException("Модель открыта только для чтения.");
            settings.Validate();
            var entries = Entries(doc);
            ElementId owner = entries.Count == 0 ? doc.ProjectInformation?.Id : entries[0].Storage.Id;
            if (owner != null) ModelEditAccess.Require(doc, new[] { owner });
            Schema schema = Schema.Lookup(SchemaId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(SchemaId);
                builder.SetSchemaName(SchemaName);
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("Version", typeof(int));
                builder.AddSimpleField("Settings", typeof(string));
                schema = builder.Finish();
            }
            void Store()
            {
                DataStorage storage = entries.Count == 0 ? DataStorage.Create(doc) : entries.OrderBy(e => RevitIds.IdOf(e.Storage.Id)).First().Storage;
                var entity = new Entity(schema);
                entity.Set("Version", FormatVersion);
                entity.Set("Settings", Serializer().Serialize(settings));
                storage.SetEntity(entity);
            }
            if (doc.IsModifiable) { Store(); return; }
            using (var tx = ModelTransaction.Start(doc, "AerBIM: настройки соединения труб"))
            {
                Store();
                tx.Commit();
            }
        }

        /// <summary>
        /// Настройки для запуска: сохранённые в проекте или подобранные автоматически.
        /// notes — что подобрано и что стоит проверить; fieldToFix — поле, которое не удалось подобрать.
        /// </summary>
        internal static PipeConnectionSettings Effective(Document doc, ICollection<ElementId> selection, out bool stored, List<string> notes, out string fieldToFix)
        {
            fieldToFix = null;
            PipeConnectionSettings saved = Read(doc);
            stored = saved != null;
            PipeConnectionSettings settings = saved ?? new PipeConnectionSettings();
            var types = new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>().ToList();
            if (!string.IsNullOrWhiteSpace(settings.PipeType) &&
                !types.Any(t => string.Equals(t.Name, settings.PipeType.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                notes.Add($"Тип трубы «{settings.PipeType}» из настроек в проекте не найден.");
                settings.PipeType = null;
            }
            if (string.IsNullOrWhiteSpace(settings.PipeType))
            {
                var tap = types.Where(t => t.Name.IndexOf("(врезка)", StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(t => t.Name).ToList();
                if (tap.Count > 0)
                {
                    settings.PipeType = tap[0].Name;
                    notes.Add($"Тип трубы подобран автоматически: «{tap[0].Name}».");
                }
                else
                {
                    string common = (selection ?? new List<ElementId>()).Select(id => doc.GetElement(id)).OfType<Pipe>()
                        .GroupBy(x => x.PipeType.Name).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
                    if (common != null)
                    {
                        settings.PipeType = common;
                        notes.Add($"Типа «(врезка)» в проекте нет. Взят самый частый тип выделенных труб: «{common}».");
                    }
                    else fieldToFix = nameof(PipeConnectionSettings.PipeType);
                }
            }
            return settings;
        }

        /// <summary>
        /// Открытые пользовательские рабочие наборы, в которых есть хотя бы одна труба или ороситель, по алфавиту.
        /// null — файл без рабочих наборов. Наличие элементов проверяется первым найденным, без полного перебора.
        /// </summary>
        internal static List<string> WorksetNames(Document doc)
        {
            if (doc == null || !doc.IsWorkshared) return null;
            var filter = new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_Sprinklers });
            var names = new List<string>();
            foreach (Workset workset in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
            {
                if (!workset.IsOpen) continue;
                using (var collector = new FilteredElementCollector(doc).WherePasses(new ElementWorksetFilter(workset.Id))
                    .WherePasses(filter).WhereElementIsNotElementType())
                    if (collector.FirstElementId() != ElementId.InvalidElementId) names.Add(workset.Name);
            }
            return names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private const int ParameterSampleLimit = 3000;

        /// <summary>
        /// Имена параметров экземпляра, общие для труб и оросителей: параметры одной трубы и объединение параметров по одному
        /// экземпляру каждого типа оросителя (StorageType не None). Нет оросителей — параметры трубы, нет труб — оросителей,
        /// нет ничего — «Комментарии». Сохранённое значение и «Комментарии» есть всегда.
        /// </summary>
        internal static List<string> MatchParameterNames(Document doc, string saved)
        {
            const string comments = "Комментарии";
            HashSet<string> NamesOf(Element element)
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (element == null) return set;
                foreach (Parameter parameter in element.Parameters)
                {
                    string name = parameter.Definition?.Name;
                    if (!string.IsNullOrWhiteSpace(name) && parameter.StorageType != StorageType.None) set.Add(name.Trim());
                }
                return set;
            }
            HashSet<string> pipe, sprinklers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anySprinkler = false;
            using (var pipes = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PipeCurves).WhereElementIsNotElementType())
                pipe = NamesOf(pipes.FirstElement());
            var types = new HashSet<ElementId>();
            int seen = 0;
            using (var collector = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Sprinklers).WhereElementIsNotElementType())
                foreach (Element sprinkler in collector)
                {
                    if (++seen > ParameterSampleLimit) break;
                    if (!types.Add(sprinkler.GetTypeId())) continue;
                    anySprinkler = true;
                    sprinklers.UnionWith(NamesOf(sprinkler));
                }
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (pipe.Count > 0 && anySprinkler) result.UnionWith(pipe.Where(sprinklers.Contains));
            else if (pipe.Count > 0) result.UnionWith(pipe);
            else if (anySprinkler) result.UnionWith(sprinklers);
            result.Add(comments);
            if (!string.IsNullOrWhiteSpace(saved)) result.Add(saved.Trim());
            return result.OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        internal static PipeType FindPipeType(Document doc, string name) =>
            string.IsNullOrWhiteSpace(name) ? null : new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>()
                .FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
