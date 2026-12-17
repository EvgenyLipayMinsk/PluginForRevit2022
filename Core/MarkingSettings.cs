using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using ARBM.CableJournalExporter.Models;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    /// <summary>Настройка одного семейства. Публичный класс: на него напрямую привязана таблица окна.</summary>
    public sealed class FamilySetting : INotifyPropertyChanged
    {
        public string Name { get; set; }
        public string Bco { get; set; }
        private bool _aps;
        private bool _security;
        private bool _souye;
        private bool? _zkps;

        public event PropertyChangedEventHandler PropertyChanged;

        public bool Aps
        {
            get => _aps;
            set
            {
                if (_aps == value) return;
                SetFlag(ref _aps, value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ZkpsOn)));
            }
        }

        public bool Security
        {
            get => _security;
            set => SetFlag(ref _security, value);
        }

        public bool Souye
        {
            get => _souye;
            set => SetFlag(ref _souye, value);
        }

        /// <summary>Явный выбор заполнения ARBM_ЗКПС, сохранённый в профиле.</summary>
        public bool? Zkps
        {
            get => _zkps;
            set
            {
                if (_zkps == value) return;
                _zkps = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ZkpsOn)));
            }
        }

        [System.Web.Script.Serialization.ScriptIgnore]
        public bool ZkpsOn
        {
            get => Zkps ?? (Aps || ZkpsByDefault(Name));
            set => Zkps = value;
        }

        private void SetFlag(ref bool field, bool value, [CallerMemberName] string property = null)
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }

        /// <summary>Умолчание для режима назначения зон по комментариям вне списка семейств АПС.</summary>
        public static bool ZkpsByDefault(string family) =>
            !System.Text.RegularExpressions.Regex.IsMatch(family ?? "", @"Изолятор|ИЗ-1|ИПР|Извещатель_Ручной", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        public bool InSystem(string system)
        {
            switch (system)
            {
                case "aps": return Aps;
                case "security": return Security;
                case "souye": return Souye;
                default: return false;
            }
        }
    }

    /// <summary>Запасы кабеля для кабельного журнала.</summary>
    internal sealed class FamilySettingPatch
    {
        public string Name { get; set; }
        public string Bco { get; set; }
        public bool? Aps { get; set; }
        public bool? Security { get; set; }
        public bool? Souye { get; set; }
        public bool? Zkps { get; set; }
        public bool HasZkps { get; set; }

        public Dictionary<string, object> Apply(MarkingAccount account)
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new ArgumentException("Укажите имя семейства.");
            string name = Name.Trim();
            FamilySetting family = account.Families.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.CurrentCultureIgnoreCase));
            object before = family == null ? null : Snapshot(family);
            if (family == null)
            {
                family = new FamilySetting { Name = name };
                account.Families.Add(family);
            }
            if (Bco != null) family.Bco = Bco;
            if (Aps.HasValue) family.Aps = Aps.Value;
            if (Security.HasValue) family.Security = Security.Value;
            if (Souye.HasValue) family.Souye = Souye.Value;
            if (HasZkps) family.Zkps = Zkps;
            return new Dictionary<string, object> { ["name"] = family.Name, ["before"] = before, ["after"] = Snapshot(family) };
        }

        private static object Snapshot(FamilySetting family) => new
        {
            bco = family.Bco, aps = family.Aps, security = family.Security,
            souye = family.Souye, zkps = family.Zkps, effectiveZkps = family.ZkpsOn,
        };
    }

    public sealed class JournalSettings
    {
        public double ApsPercent { get; set; } = 30;
        public double SecurityPercent { get; set; } = 30;
        public double SouyePercent { get; set; } = 40;
        /// <summary>Добавляется к каждой строке (кабельной линии) журнала, м.</summary>
        public double LineReserveM { get; set; }
        /// <summary>Имя стандартного общего параметра этажа или GUID другого общего параметра.</summary>
        public string FloorParameter { get; set; } = MarkingSettings.DefaultFloorParameter;
        public bool SouyeFunctionalZones { get; set; }
        public bool PartialSouyeJournal { get; set; }

        public void Validate()
        {
            if (ApsPercent < 0 || SecurityPercent < 0 || SouyePercent < 0 || LineReserveM < 0)
            {
                throw new ArgumentException("Запасы кабеля не могут быть отрицательными.");
            }
            FloorParameter = MarkingSettings.FloorParameterReference(FloorParameter);
        }
    }

    internal enum SettingsReadStatus { Missing, Ok, Corrupt, Newer }

    internal sealed class SettingsReadReport
    {
        public SettingsReadStatus Status { get; set; }
        public int SchemaVersion { get; set; } = 1;
        public List<string> Defaults { get; } = new List<string>();
    }

    /// <summary>Содержимое файла профиля. Файл можно передать другому пользователю; паролей и логинов нет.</summary>
    public sealed class MarkingAccount
    {
        public string Name { get; set; }
        public int Version { get; set; } = 1;
        public int SchemaVersion { get; set; } = 1;
        internal SettingsReadReport ReadReport { get; set; }
        public List<FamilySetting> Families { get; set; } = new List<FamilySetting>();
        /// <summary>Последние значения окна маркировки.</summary>
        public Dictionary<string, string> LastMarking { get; set; } = new Dictionary<string, string>();
        public JournalSettings Journal { get; set; } = new JournalSettings();
        /// <summary>Этажи уровней без номера в имени: «модель|уровень» → номер этажа.</summary>
        public Dictionary<string, string> LevelFloors { get; set; } = new Dictionary<string, string>();
        /// <summary>Комментарии рабочих наборов: «модель|набор» → комментарий.</summary>
        public Dictionary<string, string> WorksetComments { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>Запись в списке профилей этого компьютера.</summary>
    public sealed class ProfileEntry
    {
        public string Name { get; set; }
        public string FilePath { get; set; }
        public bool IsCurrent { get; set; }
    }

    /// <summary>Профили настроек маркировки: БЦО по семействам, участие в линии, последний формат.</summary>
    internal sealed partial class MarkingSettings
    {
        private const string DefaultProfile = "Основной";
        internal const int CurrentSchemaVersion = 2;
        private readonly Dictionary<string, FamilySetting> _families;
        private static readonly object SettingsReadLogSync = new object();
        private static string _lastSettingsReadLog;

        private MarkingSettings(IEnumerable<FamilySetting> families)
        {
            _families = Clean(families).ToDictionary(f => f.Name, StringComparer.CurrentCultureIgnoreCase);
        }

        private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AerBIM", "PluginForRevit");
        private static string IndexPath => Path.Combine(Folder, "profiles.json");

        private static List<FamilySetting> Clean(IEnumerable<FamilySetting> families) =>
            families.Where(f => !string.IsNullOrWhiteSpace(f.Name))
                .GroupBy(f => f.Name.Trim(), StringComparer.CurrentCultureIgnoreCase)
                .Select(g => { FamilySetting last = g.Last(); last.Name = g.Key; return last; })
                .ToList();

        public IEnumerable<FamilySetting> Families => _families.Values;

        // ===================== Список профилей =====================

        public static List<ProfileEntry> Profiles()
        {
            List<ProfileEntry> list = File.Exists(IndexPath)
                ? new JavaScriptSerializer().Deserialize<List<ProfileEntry>>(File.ReadAllText(IndexPath)) ?? new List<ProfileEntry>()
                : new List<ProfileEntry>();
            if (list.Count == 0)
            {
                list.Add(new ProfileEntry { Name = DefaultProfile, FilePath = Path.Combine(Folder, "profiles", DefaultProfile + ".json"), IsCurrent = true });
            }
            if (!list.Any(p => p.IsCurrent))
            {
                list[0].IsCurrent = true;
            }
            return list;
        }

        private static void WriteIndex(List<ProfileEntry> list)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(IndexPath, new JavaScriptSerializer().Serialize(list));
        }

        public static ProfileEntry Current() => Profiles().First(p => p.IsCurrent);

        public static void Select(string name) => SelectCore(name, false, false);

        internal static Dictionary<string, object> SelectForMcp(Document doc, string name, bool dryRun)
        {
            var target = SelectCore(name, dryRun, true);
            return ProfileChangeResult(doc, dryRun, target.profile, target.familyCount);
        }

        private static (ProfileEntry profile, int familyCount) SelectCore(string name, bool dryRun, bool parseAccount)
        {
            List<ProfileEntry> list = Profiles();
            var target = list.FirstOrDefault(p => Same(p.Name, name))
                ?? throw new ArgumentException($"Профиль «{name}» не найден.");
            int familyCount = parseAccount && File.Exists(target.FilePath) ? Parse(target.FilePath).Families.Count : 0;
            if (!dryRun)
            {
                foreach (ProfileEntry profile in list) profile.IsCurrent = profile == target;
                WriteIndex(list);
            }
            return (target, familyCount);
        }

        /// <summary>Новый пустой профиль в указанном файле; он становится текущим.</summary>
        public static void Create(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            AddEntry(name, path, dryRun: true);
            WriteFile(path, new MarkingAccount { Name = name });
            AddEntry(name, path);
        }

        /// <summary>Подключает полученный файл профиля; он становится текущим.</summary>
        public static void AddFromFile(string path) => AddFromFileCore(path, false);

        internal static Dictionary<string, object> ImportForMcp(Document doc, string path, bool dryRun)
        {
            var target = AddFromFileCore(path, dryRun);
            return ProfileChangeResult(doc, dryRun, target.profile, target.familyCount);
        }

        private static (ProfileEntry profile, int familyCount) AddFromFileCore(string path, bool dryRun)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new ArgumentException($"Файл не найден: {path}");
            MarkingAccount account = Parse(path);
            string name = string.IsNullOrWhiteSpace(account.Name) ? Path.GetFileNameWithoutExtension(path) : account.Name.Trim();
            return (AddEntry(name, path, dryRun), account.Families.Count);
        }

        private static Dictionary<string, object> ProfileChangeResult(Document doc, bool dryRun, ProfileEntry target, int familyCount)
        {
            var result = dryRun ? new Dictionary<string, object>() : ToResult(doc);
            result["dryRun"] = dryRun;
            result["targetProfile"] = target.Name;
            result["file"] = target.FilePath;
            result["familyCount"] = familyCount;
            result["scope"] = HasProjectProfile ? "project" : "local";
            return result;
        }

        private static ProfileEntry AddEntry(string name, string path, bool dryRun = false)
        {
            List<ProfileEntry> list = Profiles();
            if (list.Any(p => Same(p.Name, name))) throw new InvalidOperationException($"Профиль «{name}» уже есть в списке.");
            var target = new ProfileEntry { Name = name, FilePath = Path.GetFullPath(path), IsCurrent = true };
            if (!dryRun)
            {
                foreach (ProfileEntry profile in list) profile.IsCurrent = false;
                list.Add(target);
                WriteIndex(list);
            }
            return target;
        }

        /// <summary>Убирает профиль из списка. Файл удаляется, только если лежит в папке плагина.</summary>
        public static void Delete(string name)
        {
            List<ProfileEntry> list = Profiles();
            ProfileEntry target = list.FirstOrDefault(p => Same(p.Name, name)) ?? throw new ArgumentException($"Профиль «{name}» не найден.");
            if (list.Count == 1) throw new InvalidOperationException("Нельзя удалить единственный профиль.");
            list.Remove(target);
            if (target.IsCurrent) list[0].IsCurrent = true;
            WriteIndex(list);
            if (Path.GetFullPath(target.FilePath).StartsWith(Path.GetFullPath(Folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(target.FilePath))
            {
                File.Delete(target.FilePath);
            }
        }

        private static bool Same(string a, string b) => string.Equals(a, b?.Trim(), StringComparison.CurrentCultureIgnoreCase);

        // ===================== Файл профиля =====================

        public static MarkingAccount ReadAccount() => EffectiveProject?.Account ?? ReadLocalAccount();

        private static MarkingAccount ReadLocalAccount()
        {
            ProfileEntry current = Current();
            if (File.Exists(current.FilePath)) return Parse(current.FilePath);
            var account = new MarkingAccount
            {
                Name = current.Name,
                ReadReport = new SettingsReadReport { Status = SettingsReadStatus.Missing },
            };
            LogSettingsRead(current.Name, account.ReadReport);
            return account;
        }

        private static MarkingAccount Parse(string path)
        {
            return ParseSettings(File.ReadAllText(path), $"Файл профиля «{path}»", false);
        }

        private static MarkingAccount ParseSettings(string json, string source, bool project, bool log = true)
        {
            try
            {
                var serializer = SettingsSerializer();
                if (!(serializer.DeserializeObject(json) is Dictionary<string, object> raw))
                    throw new FormatException("поле Settings: ожидается объект JSON.");
                var fields = new Dictionary<string, object>(raw, StringComparer.OrdinalIgnoreCase);
                var invalid = new List<string>();
                if (!fields.TryGetValue("Families", out object families) || !(families is Array)) invalid.Add("Families");
                int schema = 1;
                if (fields.TryGetValue("SchemaVersion", out object version))
                {
                    if (!(version is int actual) || actual < 1) invalid.Add("SchemaVersion");
                    else schema = actual;
                }
                foreach (string field in new[] { "Journal", "LevelFloors", "WorksetComments", "LastMarking" })
                {
                    if (fields.TryGetValue(field, out object value) && !(value is Dictionary<string, object>) &&
                        (value != null || (project && field != "LastMarking")))
                        invalid.Add(field);
                }
                if (invalid.Count > 0) throw new FormatException("отсутствуют или повреждены поля: " + string.Join(", ", invalid) + ".");

                fields.TryGetValue("Journal", out object journalValue);
                var journalFields = journalValue is Dictionary<string, object> journalValues
                    ? new Dictionary<string, object>(journalValues, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                var journalDefaults = new JournalSettings();
                // Явное null в числовых и логических полях означает отсутствие настройки.
                if (journalValue is Dictionary<string, object>)
                {
                    foreach (var property in typeof(JournalSettings).GetProperties())
                        if (journalFields.TryGetValue(property.Name, out object value) && value == null)
                            journalFields[property.Name] = property.GetValue(journalDefaults);
                    fields["Journal"] = journalFields;
                }

                MarkingAccount account = serializer.Deserialize<MarkingAccount>(serializer.Serialize(fields));
                if (account.LastMarking == null) account.LastMarking = new Dictionary<string, string>();
                if (account.Journal == null) account.Journal = new JournalSettings();
                if (account.LevelFloors == null) account.LevelFloors = new Dictionary<string, string>();
                if (account.WorksetComments == null) account.WorksetComments = new Dictionary<string, string>();
                if (!journalFields.ContainsKey("FloorParameter") &&
                    account.LastMarking.TryGetValue("standard", out string standard) && string.Equals(standard, "eom", StringComparison.OrdinalIgnoreCase))
                    account.Journal.FloorParameter = "О_Этаж";

                var report = new SettingsReadReport
                {
                    Status = schema > CurrentSchemaVersion ? SettingsReadStatus.Newer : SettingsReadStatus.Ok,
                    SchemaVersion = schema,
                };
                foreach (var property in typeof(MarkingAccount).GetProperties().OrderBy(item => item.Name, StringComparer.Ordinal))
                    if (property.Name != nameof(MarkingAccount.SchemaVersion) && property.Name != nameof(MarkingAccount.Version) &&
                        (!fields.TryGetValue(property.Name, out object value) || value == null))
                        report.Defaults.Add($"{property.Name} → {FormatDefault(property.GetValue(account))}");
                foreach (var property in typeof(JournalSettings).GetProperties().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    // Сверяемся с исходным JSON, а не с уже подставленными значениями.
                    if (!(journalValue is Dictionary<string, object> originalJournal) ||
                        !originalJournal.Any(pair => string.Equals(pair.Key, property.Name, StringComparison.OrdinalIgnoreCase) && pair.Value != null))
                        report.Defaults.Add($"Journal.{property.Name} → {FormatDefault(property.GetValue(account.Journal))}");
                }
                account.SchemaVersion = schema;
                account.ReadReport = report;
                if (log) LogSettingsRead(source, report);
                return account;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException)
            {
                string message = $"{source}: профиль повреждён (Corrupt), поле Settings. {ex.Message}";
                if (log) PluginLog.Warn("settings.read", message);
                throw new InvalidOperationException(message, ex);
            }
        }

        private static string FormatDefault(object value)
        {
            if (value is System.Collections.IDictionary || value is JournalSettings) return "настройки по умолчанию";
            if (value is System.Collections.IList) return "пустой список";
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) is string text && text.Length != 0
                ? text : "пусто";
        }

        private static void LogSettingsRead(string source, SettingsReadReport report)
        {
            string details = $"{source} | {report.Status} | схема {report.SchemaVersion}" +
                (report.Defaults.Count == 0 ? "" : " | подставлены умолчания: " + string.Join(", ", report.Defaults));
            lock (SettingsReadLogSync)
            {
                if (_lastSettingsReadLog == details) return;
                _lastSettingsReadLog = details;
            }
            if (report.Status == SettingsReadStatus.Newer || report.Defaults.Count != 0)
                PluginLog.Warn("settings.read", details);
            else PluginLog.Info("settings.read", details);
        }

        internal static string NewerProfileMessage(int schemaVersion) =>
            $"Профиль сохранён более новой версией AerBIM Manager (схема {schemaVersion}). Обновите плагин, чтобы менять его.";

        private static void RequireWritableProfile(MarkingAccount account)
        {
            if (account != null && account.SchemaVersion > CurrentSchemaVersion)
                throw new InvalidOperationException(NewerProfileMessage(account.SchemaVersion));
        }

        private static void WriteFile(string path, MarkingAccount account)
        {
            RequireWritableProfile(account);
            if (File.Exists(path)) RequireWritableProfile(ParseSettings(File.ReadAllText(path), $"Файл профиля «{path}»", false, log: false));
            string folder = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(folder);
            account.SchemaVersion = CurrentSchemaVersion;
            account.Families = Clean(account.Families);
            DiagnosticFiles.WriteAtomic(path, System.Text.Encoding.UTF8.GetBytes(SettingsSerializer().Serialize(account)), overwrite: true);
        }

        private static void StoreAccount(MarkingAccount account)
        {
            if (HasProjectProfile) SaveProject(account);
            else WriteFile(Current().FilePath, account);
        }

        public static string Export(string path, bool overwrite = false)
        {
            path = DiagnosticFiles.ExportTarget(path, "path", overwrite, ".json");
            MarkingAccount account = CopyAccount(ReadAccount());
            RequireWritableProfile(account);
            account.SchemaVersion = CurrentSchemaVersion;
            if (HasProjectProfile)
            {
                string prefix = LevelKey(_scope.Document, "");
                Dictionary<string, string> ExportKeys(Dictionary<string, string> values) =>
                    values.ToDictionary(pair => prefix + pair.Key, pair => pair.Value);
                account.LevelFloors = ExportKeys(account.LevelFloors);
                account.WorksetComments = ExportKeys(account.WorksetComments);
            }
            account.Families = Clean(account.Families);
            DiagnosticFiles.WriteAtomic(path, System.Text.Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(account)), overwrite);
            return path;
        }

        public static void Save(IEnumerable<FamilySetting> families, JournalSettings journal)
        {
            journal.Validate();
            MarkingAccount account = CopyAccount(ReadAccount());
            account.Families = families.ToList();
            account.Journal = journal;
            StoreAccount(account);
        }

        // ===================== Этажи уровней без номера =====================

        private static string LevelKey(Document doc, string level) => Clashes.ElementIdJournal.ModelKey(doc) + "|" + (level ?? "").Trim();

        // Кэш: маркировка спрашивает этаж для каждого устройства — файл профиля читается, только если он изменился
        private static (string path, DateTime stamp, Dictionary<string, string> floors) _levelCache;
        private static (string probe, string key) _modelKeyCache;

        /// <summary>Номер этажа, заданный для уровня этого проекта (уровни без номера в имени: «Тех. пространство», «Кровля»).</summary>
        public static string LevelFloor(Document doc, string level)
        {
            if (_scope?.Document != null && _scope.Document.Equals(doc) && EffectiveProject is ProjectProfile project)
                return project.Account.LevelFloors.TryGetValue((level ?? "").Trim(), out string projectFloor) ? projectFloor : null;
            string path = Current().FilePath;
            DateTime stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            if (_levelCache.floors == null || _levelCache.path != path || _levelCache.stamp != stamp)
                _levelCache = (path, stamp, new Dictionary<string, string>(ReadAccount().LevelFloors));
            string probe = doc.PathName + "|" + doc.Title;
            if (_modelKeyCache.probe != probe) _modelKeyCache = (probe, Clashes.ElementIdJournal.ModelKey(doc));
            string key = _modelKeyCache.key + "|" + (level ?? "").Trim();
            return _levelCache.floors.TryGetValue(key, out string floor) && !string.IsNullOrWhiteSpace(floor) ? floor.Trim() : null;
        }

        /// <summary>Сохраняет этажи уровней проекта; пустое значение снимает переопределение.</summary>
        public static void SaveLevelFloors(Document doc, Dictionary<string, string> floors)
        {
            MarkingAccount account = CopyAccount(ReadAccount());
            foreach (var pair in floors)
            {
                string key = HasProjectProfile ? pair.Key.Trim() : LevelKey(doc, pair.Key);
                if (string.IsNullOrWhiteSpace(pair.Value)) account.LevelFloors.Remove(key);
                else account.LevelFloors[key] = pair.Value.Trim();
            }
            StoreAccount(account);
        }

        // ===================== Комментарии рабочих наборов =====================

        public static string WorksetComment(Document doc, string workset) =>
            ReadAccount().WorksetComments.TryGetValue(HasProjectProfile ? workset.Trim() : LevelKey(doc, workset), out string c) && !string.IsNullOrWhiteSpace(c) ? c.Trim() : null;

        public static void SaveWorksetComments(Document doc, Dictionary<string, string> comments)
        {
            MarkingAccount account = CopyAccount(ReadAccount());
            foreach (var pair in comments)
            {
                string key = HasProjectProfile ? pair.Key.Trim() : LevelKey(doc, pair.Key);
                if (string.IsNullOrWhiteSpace(pair.Value)) account.WorksetComments.Remove(key);
                else account.WorksetComments[key] = pair.Value.Trim();
            }
            StoreAccount(account);
        }

        public static void SaveLastMarking(Dictionary<string, string> values)
        {
            if (SavePersonal(values)) return;
            MarkingAccount account = CopyAccount(ReadAccount());
            account.LastMarking = values;
            StoreAccount(account);
        }

        // ===================== Запасы кабеля =====================

        /// <summary>Коэффициент запаса для расчёта длин выбранной системы.</summary>
        public static double CableFactor(string system)
        {
            JournalSettings journal = ReadAccount().Journal;
            switch (system)
            {
                case "aps": return 1 + journal.ApsPercent / 100;
                case "souye": return 1 + journal.SouyePercent / 100;
                default: return 1 + journal.SecurityPercent / 100;
            }
        }

        /// <summary>Запасы кабеля текущего профиля (копия).</summary>
        public static JournalSettings CurrentJournal()
        {
            JournalSettings j = ReadAccount().Journal ?? new JournalSettings();
            return new JournalSettings { ApsPercent = j.ApsPercent, SecurityPercent = j.SecurityPercent, SouyePercent = j.SouyePercent, LineReserveM = j.LineReserveM, FloorParameter = j.FloorParameter, SouyeFunctionalZones = j.SouyeFunctionalZones, PartialSouyeJournal = j.PartialSouyeJournal };
        }

        internal const string DefaultFloorParameter = "ADSK_Этаж";

        internal static string CurrentFloorParameter() => FloorParameterReference(CurrentJournal().FloorParameter);

        internal static string FloorParameterReference(string configured)
        {
            if (string.IsNullOrWhiteSpace(configured)) return DefaultFloorParameter;
            string reference = configured.Trim();
            if (Guid.TryParse(reference, out Guid guid) && guid != Guid.Empty) return guid.ToString();
            if (PluginParameterCheck.IsStandardFloor(reference)) return reference;
            throw new ArgumentException($"Параметр этажа «{reference}» сохранён по имени. Выберите общий параметр этажа в профиле или укажите его GUID.");
        }

        /// <summary>Запас на линию из профиля, м (добавляется к каждой строке журнала).</summary>
        public static double LineReserveM() => Math.Max(0, ReadAccount().Journal.LineReserveM);

        /// <summary>Добавляет к длине каждой строки журнала запас на линию из профиля.</summary>
        public static void ApplyLineReserve(IEnumerable<CableRecord> records)
        {
            double reserve = ReadAccount().Journal.LineReserveM;
            if (reserve <= 0) return;
            foreach (CableRecord record in records)
            {
                if (record.RouteStatus == CableRouteStatus.Unconfirmed || string.IsNullOrWhiteSpace(record.Length)) continue;
                if (!JournalRecordText.TryGetLength(record.Length, out double length))
                    throw new ArgumentException($"Некорректная длина кабеля: «{record.Length}».");
                record.Length = (length + reserve).ToString("F2");
            }
        }

        // ===================== Применение =====================

        public static MarkingSettings Load() => new MarkingSettings(ReadAccount().Families);

        /// <summary>В линии системы участвуют только семейства с галочкой этой системы.</summary>
        public bool IsInLine(string family, string system) => _families.TryGetValue(family ?? "", out FamilySetting setting) && setting.InSystem(system);

        public bool AnyInLine(string system) => _families.Values.Any(f => f.InSystem(system));

        /// <summary>Заполнять ли ARBM_ЗКПС устройствам семейства.</summary>
        public bool GetsZkps(string family) =>
            _families.TryGetValue(family ?? "", out FamilySetting setting) ? setting.ZkpsOn : FamilySetting.ZkpsByDefault(family);

        public string BcoOf(string family) =>
            _families.TryGetValue(family ?? "", out FamilySetting setting) && !string.IsNullOrWhiteSpace(setting.Bco) ? setting.Bco.Trim() : null;

        /// <summary>Строки настройки: сохранённые значения плюс семейства устройств из открытого проекта.</summary>
        public static List<FamilySetting> ForDocument(Document doc) => ForDocument(doc, Load());

        private static List<FamilySetting> ForDocument(Document doc, MarkingSettings saved)
        {
            var categories = DeviceCategories.LineDevices.ToList();
            IEnumerable<string> names = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol))
                .WherePasses(new ElementMulticategoryFilter(categories)).Cast<FamilySymbol>().Select(s => s.FamilyName);
            return names.Concat(saved.Families.Select(f => f.Name))
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, NaturalOrder.Instance)
                .Select(n => saved._families.TryGetValue(n, out FamilySetting s)
                    ? new FamilySetting { Name = n, Bco = s.Bco, Aps = s.Aps, Security = s.Security, Souye = s.Souye, Zkps = s.Zkps }
                    : new FamilySetting { Name = n })
                .ToList();
        }

        /// <summary>Семейства устройств слаботочных категорий, которые маркировка не берёт (с категорией в скобках).</summary>
        public static List<string> OtherCategoryFamilies(Document doc)
        {
            var categories = DeviceCategories.UnmarkedLowCurrent.ToList();
            return new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol))
                .WherePasses(new ElementMulticategoryFilter(categories)).Cast<FamilySymbol>()
                .Select(s => $"{s.FamilyName} ({s.Category?.Name})")
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, NaturalOrder.Instance).ToList();
        }

        /// <summary>Общие параметры экземпляров с «этаж» в имени и их устойчивые идентификаторы.</summary>
        public static Dictionary<string, string> FloorParameters(Document doc)
        {
            var choices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [DefaultFloorParameter] = DefaultFloorParameter };
            bool IsFloor(string n) => !string.IsNullOrEmpty(n) && n.IndexOf("этаж", StringComparison.CurrentCultureIgnoreCase) >= 0;
            void AddChoice(string name, Guid guid)
            {
                if (!IsFloor(name) || guid == Guid.Empty) return;
                if (PluginParameterCheck.IsStandardFloor(name))
                {
                    if (PluginParameterCheck.IsStandardFloor(guid.ToString())) choices[name] = name;
                    return;
                }
                choices[$"{name} ({guid})"] = guid.ToString();
            }
            var categories = DeviceCategories.LineDevices.ToList();
            var deviceCategories = new HashSet<long>(categories.Select(c => (long)c));
            foreach (ProjectParameterInfo parameter in ProjectParameterOperations.List(doc))
            {
                if (parameter.IsInstance && parameter.Guid.HasValue &&
                    parameter.Binding.Categories.Cast<Category>().Any(c => deviceCategories.Contains(RevitIds.IdOf(c.Id))))
                    AddChoice(parameter.Name, parameter.Guid.Value);
            }
            foreach (Element e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(categories)).WhereElementIsNotElementType().Take(300))
                foreach (Parameter p in e.Parameters)
                    if (p.IsShared && !p.IsReadOnly && p.StorageType == StorageType.String) AddChoice(p.Definition?.Name, p.GUID);
            return choices;
        }

        public static Dictionary<string, object> ToResult(Document doc) => ToResult(doc, ReadAccount());

        private static Dictionary<string, object> ToResult(Document doc, MarkingAccount account) => new Dictionary<string, object>
        {
            ["profile"] = EffectiveProject?.Account.Name ?? Current().Name,
            ["scope"] = HasProjectProfile ? "project" : "local",
            ["revision"] = ProjectRevision,
            ["settingsStatus"] = (account.ReadReport?.Status ?? SettingsReadStatus.Ok).ToString(),
            ["defaults"] = account.ReadReport?.Defaults ?? new List<string>(),
            ["schemaVersion"] = account.SchemaVersion,
            ["journal"] = account.Journal,
            ["profiles"] = Profiles().Select(p => new Dictionary<string, object> { ["name"] = p.Name, ["file"] = p.FilePath, ["current"] = p.IsCurrent }).ToList(),
            ["families"] = ForDocument(doc, new MarkingSettings(account.Families)).Select(f => new Dictionary<string, object> { ["name"] = f.Name, ["bco"] = f.Bco, ["aps"] = f.Aps, ["security"] = f.Security, ["souye"] = f.Souye, ["zkps"] = f.ZkpsOn }).ToList(),
        };

        /// <summary>Обновляет только переданные семейства текущего профиля.</summary>
        internal static Dictionary<string, object> Merge(Document doc, IEnumerable<FamilySettingPatch> changes, JournalSettings journal = null,
            bool dryRun = true, int? expectedRevision = null)
        {
            if (expectedRevision.HasValue && expectedRevision != ProjectRevision)
                throw new InvalidOperationException("Редакция общего профиля изменилась. Перечитайте настройки перед записью.");
            MarkingAccount account = CopyAccount(ReadAccount());
            if (journal != null)
            {
                journal.Validate();
                account.Journal = journal;
            }
            var familyChanges = changes.Select(change => change.Apply(account)).ToList();
            if (!dryRun) StoreAccount(account);
            Dictionary<string, object> result = dryRun ? ToResult(doc, account) : ToResult(doc);
            result["dryRun"] = dryRun;
            result["familyChanges"] = familyChanges;
            return result;
        }
    }
}
