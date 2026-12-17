using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using PluginForRevit2022.Core.Piping;
using PluginForRevit2022.Mcp;

namespace PluginForRevit2022.Core.Annotations
{
    internal sealed class AnnotationProfile
    {
        public string Name { get; set; }
        public string DimensionType { get; set; }
        public string TagBranch { get; set; }
        public string TagBranchLeader { get; set; }
        public string TagMain { get; set; }
        public string TagGroup { get; set; }
        public string ElevationType { get; set; }
        public double MainDnMm { get; set; } = 100;
        /// <summary>
        /// Минимальная длина участка для марки (мм). null — берётся minLengthMm команды.
        /// Для ответвлений (не групповой профиль) участок со сменой DN маркируется независимо от длины.
        /// </summary>
        public double? TagMinLengthMm { get; set; }
        /// <summary>Наибольший шаг соседних параллельных труб в поперечной цепочке (мм). null — groupGapMm команды.</summary>
        public double? GroupGapMm { get; set; }
        public int MaxSegments { get; set; } = 12;
        public bool ElevationsOnPlan { get; set; }
        public double MaxShiftMm { get; set; } = 3000;
        public double NoLeaderShiftMm { get; set; } = 300;
        public double LeaderOffsetPaperMm { get; set; } = 12;
        /// <summary>Отступ текста марки без выноски от оси трубы на листе (мм).</summary>
        public double InlineOffsetPaperMm { get; set; } = 1.5;
        public string[] SystemPrefixes { get; set; } = Array.Empty<string>();
        public string[] Comments { get; set; } = Array.Empty<string>();
        public string[] Worksets { get; set; } = Array.Empty<string>();
        public string[] ViewNames { get; set; } = Array.Empty<string>();
    }

    internal sealed class AnnotationProfileResolution
    {
        public AnnotationProfile Profile { get; set; }
        public string[] Matches { get; set; }
        public string Reason { get; set; }
        public string System { get; set; }
    }

    internal static class AnnotationProfiles
    {
        private static readonly Guid StorageId = new Guid("1b499fa1-d24a-4ee9-9291-d72d9400efb8");
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        private static readonly AnnotationProfile[] DetectionPreset = Soyuz();

        private static AnnotationProfile[] Soyuz() => new[]
        {
            new AnnotationProfile
            {
                Name = "ПТ", SystemPrefixes = new[] { "В21" }, Comments = new[] { "АПТ" },
                Worksets = new[] { "АПТ", "ПТ" }, ViewNames = new[] { "АПТ", "_ПТ_" },
                DimensionType = "Основной 2.5 мм_Округление до 10 мм",
                TagBranch = "Марка труб с поворотом : Диаметр DN_Без полки",
                // Эталон пользователя: полку не используем, в тесноте та же марка с короткой выноской.
                TagBranchLeader = "Марка труб с поворотом : Диаметр DN_Без полки",
                TagMain = "Марка труб : Сокращение системы, диаметр",
                ElevationType = "Фасад - Вниз - Проектная", TagMinLengthMm = 300,
                // Эталон пользователя (R2, 2026-12-11): магистраль тоже «DN» без выноски, выноска короткая.
                MainDnMm = 10000, LeaderOffsetPaperMm = 5, GroupGapMm = 3000,
            },
            new AnnotationProfile
            {
                Name = "ВПВ", SystemPrefixes = new[] { "В2" }, Comments = new[] { "ВПВ" },
                Worksets = new[] { "ВПВ" }, ViewNames = new[] { "ВПВ" },
                DimensionType = "Основной 2.5 мм_Округление до 10 мм",
                TagGroup = "Марка труб с поворотом : Сокращение системы, диаметр",
                ElevationType = "Фасад - Вниз - Проектная", ElevationsOnPlan = true,
            }
        };

        /// <summary>
        /// Альтернативы типов пресета: в проектах одного заказчика семейства марок называются по-разному
        /// (UO: «Марка труб с поворотом», R1/R2: «Марка труб_Поворот с компонентом»). Берётся первый найденный.
        /// Тип размера без копии «_Округление до 10 мм» допустим: копию создаёт dimension_pipes при записи.
        /// </summary>
        private static readonly Dictionary<string, string[]> PresetAlternatives = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Основной 2.5 мм_Округление до 10 мм"] = new[] { "Основной 2.5 мм" },
            ["Марка труб с поворотом : Диаметр DN_Без полки"] = new[] { "Марка труб_Поворот с компонентом : Диаметр DN_Без полки" },
            ["Марка труб с поворотом : Диаметр DN_С полкой"] = new[] { "Марка труб_Поворот с компонентом : Диаметр DN_С полкой" },
            ["Марка труб : Сокращение системы, диаметр"] = new[] { "Марка труб : Сокращение системы, диаметр, комментарий" },
            ["Марка труб с поворотом : Сокращение системы, диаметр"] = new[] { "Марка труб : Сокращение системы, диаметр, комментарий" },
        };

        private static void ApplyPresetAlternatives(AnnotationProfile p, TypeCatalog types, ICollection<string> notes)
        {
            string Pick(string field, string value, TypeInfo[] choices)
            {
                if (value == null || TypeCount(value, choices) == 1 || !PresetAlternatives.TryGetValue(value, out var alternatives))
                    return value;
                string found = alternatives.FirstOrDefault(alternative => TypeCount(alternative, choices) == 1);
                if (found == null) return value;
                notes.Add($"{p.Name}: {field} «{value}» нет в проекте, выбран «{found}».");
                return found;
            }
            p.DimensionType = Pick("dimensionType", p.DimensionType, types.Dimensions);
            p.TagBranch = Pick("tagBranch", p.TagBranch, types.Tags);
            p.TagBranchLeader = Pick("tagBranchLeader", p.TagBranchLeader, types.Tags);
            p.TagMain = Pick("tagMain", p.TagMain, types.Tags);
            p.TagGroup = Pick("tagGroup", p.TagGroup, types.Tags);
            p.ElevationType = Pick("elevationType", p.ElevationType, types.Elevations);
        }

        private static int TypeCount(string value, IEnumerable<TypeInfo> choices)
        {
            string[] parts = value.Split(new[] { ':' }, 2).Select(part => part.Trim()).ToArray();
            return choices.Count(item => parts.Length == 1 ? Names.Equals(item.Name, parts[0]) :
                Names.Equals(item.Family, parts[0]) && Names.Equals(item.Name, parts[1]));
        }

        internal static IReadOnlyList<AnnotationProfile> Read(Document doc)
        {
            return ReadSnapshot(doc).Profiles;
        }

        private sealed class Snapshot
        {
            internal List<AnnotationProfile> Profiles = new List<AnnotationProfile>();
            internal int Revision;
        }

        private static Snapshot ReadSnapshot(Document doc)
        {
            var schema = Schema.Lookup(StorageId);
            if (schema == null || doc.ProjectInformation == null) return new Snapshot();
            var entity = doc.ProjectInformation.GetEntity(schema);
            if (!entity.IsValid()) return new Snapshot();

            string json = entity.Get<string>("Profiles");
            var profiles = new JavaScriptSerializer().Deserialize<List<AnnotationProfile>>(json);
            if (profiles == null || profiles.Any(value => value == null || string.IsNullOrWhiteSpace(value.Name)) ||
                profiles.Select(value => value.Name).Distinct(Names).Count() != profiles.Count)
                throw new InvalidOperationException("Профили оформления проекта повреждены или содержат повторяющиеся имена.");
            return new Snapshot { Profiles = profiles, Revision = entity.Get<int>("Revision") };
        }

        internal static object Get(Document doc)
        {
            var snapshot = ReadSnapshot(doc);
            return new
            {
                profiles = snapshot.Profiles,
                revision = snapshot.Revision,
                detectionOrder = new[] { "systemPrefix", "comments", "workset", "viewName" },
                presets = new[] { new { name = "СОЮЗ", profiles = Soyuz() } },
                availableTypes = AvailableTypes(doc),
            };
        }

        internal static object Set(Document doc, McpArgs args)
        {
            string name = args.String("name")?.Trim();
            string preset = args.String("preset")?.Trim();
            string action = args.String("action")?.Trim() ?? "upsert";
            bool dryRun = args.Bool("dryRun") ?? true;
            if (action != "upsert" && action != "delete") throw new ArgumentException("action: upsert или delete.");
            if (action == "delete" && (preset != null || args.Object("settings") != null))
                throw new ArgumentException("Для удаления укажите только имя профиля.");
            if (name == null && (preset == null || action == "delete"))
                throw new ArgumentException("Укажите имя профиля или пресет СОЮЗ.");
            if (preset != null && !Names.Equals(preset, "СОЮЗ")) throw new ArgumentException("Доступный пресет: СОЮЗ.");

            var snapshot = ReadSnapshot(doc);
            if (args.Int("expectedRevision") is int expected && expected != snapshot.Revision)
                throw new InvalidOperationException("Профили оформления изменились. Перечитайте их и повторите.");

            var patch = args.Object("settings");
            if (name == null && patch != null)
                throw new ArgumentException("Для настройки полей пресета укажите имя профиля.");
            var next = snapshot.Profiles.ToList();
            var changed = new List<AnnotationProfile>();
            var types = AvailableTypes(doc);
            var notes = new List<string>();
            if (action == "delete")
            {
                if (next.RemoveAll(old => Names.Equals(old.Name, name)) == 0)
                    throw new ArgumentException($"Профиль «{name}» не найден.");
            }
            else
            {
                if (preset != null)
                {
                    changed.AddRange(Soyuz().Where(item => name == null || Names.Equals(item.Name, name)));
                    if (changed.Count == 0) throw new ArgumentException($"В пресете СОЮЗ нет профиля «{name}».");
                }
                else
                {
                    var existing = next.FirstOrDefault(item => Names.Equals(item.Name, name));
                    changed.Add(existing == null ? new AnnotationProfile { Name = name } : Copy(existing));
                }
                foreach (var item in changed)
                {
                    if (preset != null) ApplyPresetAlternatives(item, types, notes);
                    Patch(item, patch);
                    next.RemoveAll(old => Names.Equals(old.Name, item.Name));
                    next.Add(item);
                }
            }

            string[] missing = changed.SelectMany(item => MissingTypes(item, types)).ToArray();
            if (missing.Length > 0) return new { dryRun, applied = false, needsInput = "settings", missing, notes, availableTypes = types, revision = snapshot.Revision };

            next.Sort((left, right) => Names.Compare(left.Name, right.Name));
            if (!dryRun) Save(doc, snapshot.Revision, next);
            return new { dryRun, applied = !dryRun, revision = dryRun ? snapshot.Revision : snapshot.Revision + 1, notes, profiles = next };
        }

        private static AnnotationProfile Copy(AnnotationProfile original)
        {
            var serializer = new JavaScriptSerializer();
            return serializer.Deserialize<AnnotationProfile>(serializer.Serialize(original));
        }

        private static void Patch(AnnotationProfile p, McpArgs args)
        {
            if (args == null) return;
            if (args.HasKey("dimensionType")) p.DimensionType = args.String("dimensionType")?.Trim();
            if (args.HasKey("tagBranch")) p.TagBranch = args.String("tagBranch")?.Trim();
            if (args.HasKey("tagBranchLeader")) p.TagBranchLeader = args.String("tagBranchLeader")?.Trim();
            if (args.HasKey("tagMain")) p.TagMain = args.String("tagMain")?.Trim();
            if (args.HasKey("tagGroup")) p.TagGroup = args.String("tagGroup")?.Trim();
            if (args.HasKey("elevationType")) p.ElevationType = args.String("elevationType")?.Trim();
            p.MainDnMm = args.Double("mainDnMm") ?? p.MainDnMm;
            if (args.HasKey("tagMinLengthMm")) p.TagMinLengthMm = args.Double("tagMinLengthMm");
            if (args.HasKey("groupGapMm")) p.GroupGapMm = args.Double("groupGapMm");
            if (p.GroupGapMm.HasValue) PipeGeometry.ValidateDistance(p.GroupGapMm.Value, "groupGapMm");
            if (p.TagMinLengthMm.HasValue) PipeGeometry.ValidateDistance(p.TagMinLengthMm.Value, "tagMinLengthMm");
            p.MaxSegments = args.Int("maxSegments") ?? p.MaxSegments;
            p.ElevationsOnPlan = args.Bool("elevationsOnPlan") ?? p.ElevationsOnPlan;
            p.MaxShiftMm = args.Double("maxShiftMm") ?? p.MaxShiftMm;
            p.NoLeaderShiftMm = args.Double("noLeaderShiftMm") ?? p.NoLeaderShiftMm;
            p.LeaderOffsetPaperMm = args.Double("leaderOffsetPaperMm") ?? p.LeaderOffsetPaperMm;
            p.InlineOffsetPaperMm = args.Double("inlineOffsetPaperMm") ?? p.InlineOffsetPaperMm;
            PipeGeometry.ValidateDistance(p.InlineOffsetPaperMm, "inlineOffsetPaperMm");
            if (args.HasKey("systemPrefixes")) p.SystemPrefixes = Clean(args.StringList("systemPrefixes"));
            if (args.HasKey("comments")) p.Comments = Clean(args.StringList("comments"));
            if (args.HasKey("worksets")) p.Worksets = Clean(args.StringList("worksets"));
            if (args.HasKey("viewNames")) p.ViewNames = Clean(args.StringList("viewNames"));
            if (p.MaxSegments < 1 || p.MaxSegments > 12) throw new ArgumentOutOfRangeException("maxSegments", "Укажите от 1 до 12 сегментов.");
            PipeGeometry.ValidateDistance(p.MainDnMm, "mainDnMm");
            PipeGeometry.ValidateDistance(p.MaxShiftMm, "maxShiftMm");
            PipeGeometry.ValidateDistance(p.NoLeaderShiftMm, "noLeaderShiftMm");
            PipeGeometry.ValidateDistance(p.LeaderOffsetPaperMm, "leaderOffsetPaperMm");
            if (p.MaxShiftMm > 3000 || p.NoLeaderShiftMm > 300)
                throw new ArgumentException("Предел сдвига: 3000 мм, без выноски: 300 мм.");
        }

        private static string[] Clean(IEnumerable<string> values) => values
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(Names).ToArray();

        private static void Save(Document doc, int expectedRevision, List<AnnotationProfile> profiles)
        {
            var owner = doc.ProjectInformation ?? throw new InvalidOperationException("В модели нет сведений о проекте.");
            ModelEditAccess.Require(doc, new[] { owner.Id });
            if (ReadSnapshot(doc).Revision != expectedRevision)
                throw new InvalidOperationException("Профили оформления изменились. Перечитайте их и повторите.");
            var schema = Schema.Lookup(StorageId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(StorageId);
                builder.SetSchemaName("AerBIMAnnotationProfiles");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("Profiles", typeof(string));
                builder.AddSimpleField("Revision", typeof(int));
                schema = builder.Finish();
            }
            using (var transaction = ModelTransaction.Start(doc, "AerBIM: профили оформления"))
            {
                var entity = new Entity(schema);
                entity.Set("Profiles", new JavaScriptSerializer().Serialize(profiles));
                entity.Set("Revision", checked(expectedRevision + 1));
                owner.SetEntity(entity);
                transaction.Commit();
            }
        }

        private sealed class TypeInfo
        {
            public string Name { get; set; }
            public string Family { get; set; }
            public long Id { get; set; }
        }

        private sealed class TypeCatalog
        {
            public TypeInfo[] Dimensions { get; set; }
            public TypeInfo[] Tags { get; set; }
            public TypeInfo[] Elevations { get; set; }
        }

        private static TypeCatalog AvailableTypes(Document doc)
        {
            var dimensions = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().ToList();
            var elevations = new FilteredElementCollector(doc).OfClass(typeof(SpotDimensionType)).Cast<SpotDimensionType>()
                .Where(type => type.StyleType == DimensionStyleType.SpotElevation);
            TypeInfo Info(ElementType type) => new TypeInfo { Name = type.Name, Family = type.FamilyName, Id = RevitIds.IdOf(type.Id) };
            TypeInfo[] Ordered(IEnumerable<ElementType> values) => values.Select(Info).OrderBy(item => item.Family, Names)
                .ThenBy(item => item.Name, Names).ThenBy(item => item.Id).ToArray();
            return new TypeCatalog
            {
                Dimensions = Ordered(dimensions.Where(type => type.StyleType == DimensionStyleType.Linear)),
                Elevations = Ordered(elevations),
                Tags = Ordered(new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_PipeTags).Cast<FamilySymbol>()),
            };
        }

        private static IEnumerable<string> MissingTypes(AnnotationProfile p, TypeCatalog types)
        {
            string Check(string field, string value, IEnumerable<TypeInfo> choices)
            {
                if (value == null) return null;
                int count = TypeCount(value, choices);
                return count == 1 ? null : $"{p.Name}: {field} «{value}» — {(count == 0 ? "тип не найден" : "тип неоднозначен, укажите семейство")}.";
            }
            return new[]
            {
                Check("dimensionType", p.DimensionType, types.Dimensions),
                Check("tagBranch", p.TagBranch, types.Tags), Check("tagBranchLeader", p.TagBranchLeader, types.Tags),
                Check("tagMain", p.TagMain, types.Tags), Check("tagGroup", p.TagGroup, types.Tags),
                Check("elevationType", p.ElevationType, types.Elevations),
            }.Where(error => error != null);
        }

        internal static AnnotationProfileResolution Resolve(Document doc, View view, Element element, string explicitProfile,
            IReadOnlyDictionary<string, string> systemMap, IReadOnlyList<AnnotationProfile> profiles)
        {
            if (!string.IsNullOrWhiteSpace(explicitProfile))
                return ResolveSignals(explicitProfile, null, null, null, null, systemMap, profiles);

            string abbreviation = element == null ? null : PipeGeometry.SystemAbbreviation(element);
            // Оборудование и спринклеры хранят сокращение системы в другом встроенном параметре.
            if (string.IsNullOrWhiteSpace(abbreviation) && element != null)
                abbreviation = element.get_Parameter(BuiltInParameter.RBS_DUCT_PIPE_SYSTEM_ABBREVIATION_PARAM)?.AsString()?.Trim();
            if (string.IsNullOrWhiteSpace(abbreviation) && element is MEPCurve pipe && pipe.MEPSystem != null)
                abbreviation = PipeGeometry.SystemAbbreviation(pipe.MEPSystem) ??
                    PipeGeometry.SystemAbbreviation(pipe.Document.GetElement(pipe.MEPSystem.GetTypeId()) ?? pipe);
            string comment = element == null ? null : DeviceMarkingOperations.CommentOf(element);
            string workset = element == null || !element.Document.IsWorkshared ? null :
                element.Document.GetWorksetTable().GetWorkset(element.WorksetId)?.Name;
            return ResolveSignals(null, abbreviation, comment, workset, view?.Name, systemMap, profiles);
        }

        internal static AnnotationProfileResolution ResolveSignals(string explicitProfile, string abbreviation, string comment,
            string workset, string viewName, IReadOnlyDictionary<string, string> systemMap, IReadOnlyList<AnnotationProfile> profiles)
        {
            AnnotationProfile Find(string name) => profiles.FirstOrDefault(item => Names.Equals(item.Name, name));
            AnnotationProfileResolution Result(string[] matches, string system)
            {
                var profile = matches.Length == 1 ? Find(matches[0]) : null;
                return new AnnotationProfileResolution
                {
                    Profile = profile, Matches = matches, System = system,
                    Reason = matches.Length > 1 ? "conflicting_system" : matches.Length == 0 ? "unknown_system" :
                        profile == null ? "profile_not_configured" : null,
                };
            }
            if (!string.IsNullOrWhiteSpace(explicitProfile)) return Result(new[] { explicitProfile.Trim() }, explicitProfile.Trim());

            // Пресет распознаёт систему для подсказки, но не становится настройкой проекта.
            var detection = profiles.Concat(DetectionPreset.Where(item => Find(item.Name) == null)).ToList();
            var configured = detection.SelectMany(item => (item.SystemPrefixes ?? Array.Empty<string>())
                .Select(prefix => new KeyValuePair<string, string>(prefix, item.Name)));
            var overrides = systemMap == null ? new List<KeyValuePair<string, string>>() : systemMap
                .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value))
                .Select(item => new KeyValuePair<string, string>(item.Key.Trim(), item.Value.Trim())).ToList();
            var prefixMatches = overrides.Concat(configured.Where(item => !overrides.Any(value => Names.Equals(value.Key, item.Key))))
                .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(abbreviation) &&
                    abbreviation.Trim().StartsWith(item.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            int longest = prefixMatches.Count == 0 ? 0 : prefixMatches.Max(item => item.Key.Length);
            var mostSpecific = prefixMatches.Where(item => item.Key.Length == longest).ToList();
            var mapped = mostSpecific.Where(item => overrides.Any(value => Names.Equals(value.Key, item.Key)))
                .Select(item => item.Value).Distinct(Names).ToArray();
            if (mapped.Length > 0) return Result(mapped, abbreviation?.Trim());
            var hits = mostSpecific.Select(item => item.Value).ToList();

            // Решение Q18: признаки, давшие разные профили, — вопрос пользователю, а не выбор первого.
            void AddMatches(string value, Func<AnnotationProfile, string[]> signs)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                hits.AddRange(detection.Where(item => (signs(item) ?? Array.Empty<string>())
                    .Any(sign => !string.IsNullOrWhiteSpace(sign) && value.IndexOf(sign, StringComparison.OrdinalIgnoreCase) >= 0))
                    .Select(item => item.Name));
            }
            AddMatches(comment, item => item.Comments);
            AddMatches(workset, item => item.Worksets);
            AddMatches(viewName, item => item.ViewNames);
            return Result(hits.Distinct(Names).ToArray(), abbreviation?.Trim());
        }
    }
}
