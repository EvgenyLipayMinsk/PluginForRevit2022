using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Clashes
{
    internal sealed class ClashProfile
    {
        internal const string Avoid = "avoid", Prefer = "prefer", Ignore = "ignore", AvoidConfirm = "avoid_confirm";

        private static readonly Guid SchemaId = new Guid("1AED8B32-644A-40D7-9DD9-19C3E84C8DA0");
        private static readonly BuiltInCategory[] Air =
        {
            BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_DuctFitting,
            BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_DuctTerminal, BuiltInCategory.OST_MechanicalEquipment,
            BuiltInCategory.OST_DuctInsulations,
        };
        private static readonly BuiltInCategory[] Water =
        {
            BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory,
            BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_PipeInsulations,
        };
        private static readonly BuiltInCategory[] Structure =
        {
            BuiltInCategory.OST_Floors, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns,
            BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_Walls,
        };

        internal static readonly BuiltInCategory[] ObstacleCategories = Air.Concat(Water).Concat(Structure).ToArray();

        public double ClearanceMm { get; set; } = 30;
        public double ToleranceMm { get; set; } = 10;
        public Dictionary<string, string> Keywords { get; set; } = DefaultKeywords();
        public Dictionary<string, string> Links { get; set; } = NewRules();
        public Dictionary<string, string> HostCategories { get; set; } = DefaultHostCategories();
        internal int Revision { get; private set; }

        private static Dictionary<string, string> NewRules() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static Dictionary<string, string> DefaultHostCategories() =>
            ObstacleCategories.Where(c => c != BuiltInCategory.OST_Walls && !IsInsulationCategory(c))
                .Concat(new[] { BuiltInCategory.OST_Sprinklers }).ToDictionary(c => c.ToString(), c => Avoid, Comparer);

        private static bool IsInsulationCategory(BuiltInCategory category) =>
            category == BuiltInCategory.OST_PipeInsulations || category == BuiltInCategory.OST_DuctInsulations;

        internal static Element Primary(Element element) => element is InsulationLiningBase insulation
            ? element.Document.GetElement(insulation.HostElementId) : element;

        private static Dictionary<string, string> DefaultKeywords() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ОВ"] = Avoid, ["АОВ"] = Avoid, ["ОВиК"] = Avoid, ["ВК"] = Avoid, ["КЖ"] = Avoid, ["КМ"] = Avoid,
            ["АР"] = Ignore, ["ЭОМ"] = Ignore, ["ЭМ"] = Ignore, ["ЭО"] = Ignore, ["СС"] = Ignore, ["ПТ"] = Ignore,
        };

        internal sealed class LinkRule
        {
            public RevitLinkInstance Instance;
            public Document Document;
            public string Keyword, ClashClass;
            public bool Explicit;
            public long Id => RevitIds.IdOf(Instance.Id);

            public Dictionary<string, object> ToResult() => new Dictionary<string, object>
            {
                ["id"] = Id, ["name"] = Instance.Name, ["title"] = Document?.Title,
                ["loaded"] = Document != null, ["discipline"] = Keyword, ["clashClass"] = ClashClass, ["explicit"] = Explicit,
            };
        }

        private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

        internal List<LinkRule> ResolveLinks(Document doc, ICollection<string> warnings,
            bool summarize = false, OperationBudget budget = null)
        {
            var results = new List<LinkRule>();
            var unloaded = new List<string>();
            var unclassified = new List<string>();
            if (Revision > 0 && !Keywords.ContainsKey("КМ"))
                warnings.Add("В сохранённом профиле отсутствует ключ КМ. Добавьте его через set_clash_profile.");
            string[] keywords = Keywords.Keys.OrderByDescending(x => x.Length).ThenBy(x => x, Comparer).ToArray();
            foreach (RevitLinkInstance instance in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                if (budget?.Expired == true) break;
                Document linked = instance.GetLinkDocument();
                string[] tokens = instance.Name.Split('_');
                string keyword = keywords.FirstOrDefault(k => tokens.Any(t => t.StartsWith(k, StringComparison.OrdinalIgnoreCase)));
                bool explicitRule = Links.TryGetValue(RevitIds.IdOf(instance.Id).ToString(CultureInfo.InvariantCulture), out string classification) ||
                    Links.TryGetValue(instance.Name, out classification) ||
                    (linked != null && Links.TryGetValue(linked.Title, out classification));
                if (!explicitRule) classification = keyword == null ? Ignore : Keywords[keyword];
                if (linked == null) unloaded.Add(instance.Name);
                if (!explicitRule && keyword == null) unclassified.Add(instance.Name);
                results.Add(new LinkRule { Instance = instance, Document = linked, ClashClass = classification, Keyword = keyword, Explicit = explicitRule });
            }
            AppendLinkWarnings(unloaded, "не загружена", "Не загружены");
            AppendLinkWarnings(unclassified, "не классифицирована", "Не классифицированы");
            return results;

            void AppendLinkWarnings(List<string> names, string single, string many)
            {
                if (names.Count == 0) return;
                if (summarize) warnings.Add($"{many} связи ({names.Count}): {string.Join(", ", names.Distinct())}.");
                else foreach (string name in names) warnings.Add($"Связь «{name}» {single}.");
            }
        }

        internal IEnumerable<BuiltInCategory> CategoriesFor(LinkRule link)
        {
            if (link == null)
            {
                return HostCategories.Where(x => x.Value != Ignore)
                    .Select(x => (BuiltInCategory)Enum.Parse(typeof(BuiltInCategory), x.Key, true))
                    .Concat(new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Sprinklers,
                        BuiltInCategory.OST_PipeInsulations, BuiltInCategory.OST_DuctInsulations }).Distinct();
            }
            if (link.ClashClass == Ignore) return Enumerable.Empty<BuiltInCategory>();
            if (Comparer.Equals(link.Keyword, "ОВ") || Comparer.Equals(link.Keyword, "АОВ") || Comparer.Equals(link.Keyword, "ОВиК")) return Air.Concat(Water);
            if (Comparer.Equals(link.Keyword, "ВК")) return Water;
            if (Comparer.Equals(link.Keyword, "КЖ") || Comparer.Equals(link.Keyword, "КМ")) return Structure;
            return ObstacleCategories;
        }

        internal string Classify(Element element, LinkRule link)
        {
            element = Primary(element);
            if (element?.Category == null || ClashOperations.IsRouteFamily(element)) return Ignore;
            string category = ((BuiltInCategory)RevitIds.IdOf(element.Category.Id)).ToString();
            bool explicitHostRule = HostCategories.TryGetValue(category, out string hostClass);
            string defaultHost = IsCategory(element, BuiltInCategory.OST_Sprinklers) ? Avoid : Ignore;
            string result = link?.ClashClass ?? hostClass ?? defaultHost;
            if (!IsCategory(element, BuiltInCategory.OST_Walls)) return result;
            bool structural = element.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT)?.AsInteger() == 1;
            if (structural && link != null && result != Ignore && Comparer.Equals(link.Keyword, "КЖ"))
                return AvoidConfirm;
            if (structural && link == null && !explicitHostRule) return Avoid;
            if (structural && link != null && Comparer.Equals(link.Keyword, "КМ")) return result;
            return link?.Explicit == true || explicitHostRule ? result : Ignore;
        }

        internal static bool IsFireNetworkElement(Element element)
        {
            if (element == null) return false;
            if (IsCategory(element, BuiltInCategory.OST_Sprinklers)) return true;
            if (!(IsPipe(element) || IsPipeFitting(element) || IsCategory(element, BuiltInCategory.OST_PipeAccessory))) return false;
            if (IsFireSystemType(element.Document, SystemTypeId(element))) return true;
            return EndConnectors(element).Any(connector =>
                IsFireSystemType(element.Document, connector.MEPSystem?.GetTypeId()));
        }

        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer();

        private static List<DataStorage> Entries(Document doc)
        {
            Schema schema = Schema.Lookup(SchemaId);
            if (schema == null) return new List<DataStorage>();
            return new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).WherePasses(new ExtensibleStorageFilter(SchemaId))
                .Cast<DataStorage>().Where(x => x.GetEntity(schema).IsValid()).ToList();
        }

        private static DataStorage Entry(Document doc)
        {
            var entries = Entries(doc);
            if (entries.Count > 1)
                throw new InvalidOperationException("В проекте несколько профилей коллизий. ID: " +
                    string.Join(", ", entries.Select(e => RevitIds.IdOf(e.Id))) + ".");
            return entries.SingleOrDefault();
        }

        internal static ClashProfile Read(Document doc) => Read(Entry(doc));

        private static ClashProfile Read(DataStorage storage)
        {
            if (storage == null) return new ClashProfile();
            Entity entity = storage.GetEntity(Schema.Lookup(SchemaId));
            var profile = Serializer().Deserialize<ClashProfile>(entity.Get<string>("Profile"))
                ?? throw new InvalidOperationException("Профиль коллизий повреждён.");
            profile.Revision = entity.Get<int>("Revision");
            profile.Keywords = NormalizeRules(profile.Keywords, false);
            profile.Links = NormalizeRules(profile.Links, false);
            profile.HostCategories = NormalizeRules(profile.HostCategories, true);
            ValidateDistance(profile.ClearanceMm, "clearanceMm");
            ValidateDistance(profile.ToleranceMm, "toleranceMm");
            return profile;
        }

        private Dictionary<string, object> Describe(Document doc)
        {
            var warnings = new List<string>();
            var resolved = ResolveLinks(doc, warnings);
            return new Dictionary<string, object>
            {
                ["stored"] = Revision > 0, ["revision"] = Revision, ["clearanceMm"] = ClearanceMm, ["toleranceMm"] = ToleranceMm,
                ["keywords"] = Keywords, ["linkOverrides"] = Links, ["hostCategories"] = HostCategories,
                ["links"] = resolved.Select(x => x.ToResult()).ToList(), ["warnings"] = warnings,
            };
        }

        internal static Dictionary<string, object> Get(Document doc) => Read(doc).Describe(doc);

        internal static Dictionary<string, object> Set(Document doc, IDictionary<string, object> patch,
            int? expectedRevision, bool useDefaults, bool dryRun)
        {
            if (doc == null || doc.IsFamilyDocument) throw new InvalidOperationException("Откройте проект Revit.");
            if (!useDefaults && (patch == null || patch.Count == 0))
                throw new ArgumentException("Укажите настройки профиля или useDefaults=true.");
            DataStorage storage = Entry(doc);
            ClashProfile current = Read(storage);
            if (expectedRevision.HasValue && expectedRevision.Value != current.Revision)
                throw new InvalidOperationException($"Профиль коллизий изменился: ожидалась редакция {expectedRevision}, в модели {current.Revision}.");

            ClashProfile proposed = useDefaults ? new ClashProfile() : current;
            int previous = current.Revision;
            proposed.Revision = previous;
            if (patch != null) proposed.Apply(patch);
            var result = proposed.Describe(doc);
            result["dryRun"] = dryRun;
            result["previousRevision"] = previous;
            if (dryRun)
            {
                result["summary"] = "Предпросмотр профиля. Для записи передайте dryRun=false.";
                return result;
            }
            if (doc.IsReadOnly) throw new InvalidOperationException("Модель открыта только для чтения.");
            ElementId owner = storage?.Id ?? doc.ProjectInformation?.Id;
            if (owner == null) throw new InvalidOperationException("В проекте недоступны сведения о проекте.");
            ModelEditAccess.Require(doc, new[] { owner });

            Schema schema = Schema.Lookup(SchemaId) ?? CreateSchema();
            int next = checked(previous + 1);
            using (var tx = ModelTransaction.Start(doc, "AerBIM: профиль коллизий"))
            {
                storage = storage ?? DataStorage.Create(doc);
                var entity = new Entity(schema);
                entity.Set("Revision", next);
                entity.Set("Profile", Serializer().Serialize(proposed));
                storage.SetEntity(entity);
                tx.Commit();
            }
            result["stored"] = true;
            result["revision"] = next;
            result["storageId"] = RevitIds.IdOf(storage.Id);
            return result;
        }

        private void Apply(IDictionary<string, object> patch)
        {
            foreach (var field in patch)
            {
                switch (field.Key)
                {
                    case "clearanceMm": ClearanceMm = Distance(field.Value, field.Key); break;
                    case "toleranceMm": ToleranceMm = Distance(field.Value, field.Key); break;
                    case "keywords": Keywords = ParseRules(field.Value, field.Key, false); break;
                    case "links": Links = ParseRules(field.Value, field.Key, false); break;
                    case "hostCategories": HostCategories = ParseRules(field.Value, field.Key, true); break;
                    default: throw new ArgumentException("Неизвестная настройка профиля: " + field.Key);
                }
            }
        }

        private static double Distance(object value, string name)
        {
            if (!(value is int || value is long || value is double || value is decimal || value is float))
                throw new ArgumentException($"Укажите число для {name}.");
            double distance = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            ValidateDistance(distance, name);
            return distance;
        }

        private static Dictionary<string, string> ParseRules(object value, string name, bool categories)
        {
            if (!(value is IDictionary<string, object> raw)) throw new ArgumentException($"Укажите объект для {name}.");
            return NormalizeRules(raw.Select(x => new KeyValuePair<string, string>(x.Key, x.Value as string)), categories);
        }

        private static Dictionary<string, string> NormalizeRules(IEnumerable<KeyValuePair<string, string>> rules, bool categories)
        {
            if (rules == null) throw new ArgumentException("Пустой набор правил профиля коллизий.");
            var normalized = NewRules();
            foreach (var item in rules)
            {
                string key = item.Key?.Trim();
                string value = item.Value?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(key) || (value != Avoid && value != Prefer && value != Ignore))
                    throw new ArgumentException($"Правило «{item.Key}» должно содержать класс avoid, prefer или ignore.");
                if (categories)
                {
                    if (!key.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ||
                        !Enum.TryParse(key, true, out BuiltInCategory category) || !Enum.IsDefined(typeof(BuiltInCategory), category))
                        throw new ArgumentException("Неизвестная категория: " + key);
                    key = category.ToString();
                }
                if (normalized.ContainsKey(key)) throw new ArgumentException("Повторное правило профиля коллизий: " + key);
                normalized.Add(key, value);
            }
            return normalized;
        }

        private static Schema CreateSchema()
        {
            var builder = new SchemaBuilder(SchemaId);
            builder.SetSchemaName("AerBimClashProfile");
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField("Revision", typeof(int));
            builder.AddSimpleField("Profile", typeof(string));
            return builder.Finish();
        }
    }
}
