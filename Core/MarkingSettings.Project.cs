using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace PluginForRevit2022.Core
{
    internal sealed partial class MarkingSettings
    {
        private static readonly Guid ProjectSchemaId = new Guid("4C843D01-5FB9-46DD-8F4B-969AAAE0B87C");
        [ThreadStatic] private static SettingsScope _scope;

        private sealed class SettingsScope : IDisposable
        {
            private readonly SettingsScope _previous;
            private bool _loaded;
            private ProjectProfile _project;
            public readonly Document Document;

            public SettingsScope(Document document)
            {
                Document = document;
                _previous = _scope;
                _scope = this;
            }

            public ProjectProfile Project
            {
                get
                {
                    if (!_loaded)
                    {
                        _project = ReadProject(Document);
                        _loaded = true;
                    }
                    return _project;
                }
                set { _project = value; _loaded = true; }
            }

            public void Dispose() => _scope = _previous;
        }

        private sealed class ProjectProfile
        {
            public ElementId Storage;
            public int Revision;
            public MarkingAccount Account;
        }

        internal static IDisposable ModelScope(Document document) => new SettingsScope(document);
        private static ProjectProfile EffectiveProject => _scope?.Project;
        internal static bool HasProjectProfile => EffectiveProject != null;
        internal static int? ProjectRevision => EffectiveProject?.Revision;
        internal static ElementId ProjectSettingsElement(Document doc) =>
            _scope?.Document != null && _scope.Document.Equals(doc) ? EffectiveProject?.Storage ?? doc.ProjectInformation?.Id : null;
        internal static string ProfileTitle => EffectiveProject is ProjectProfile profile
            ? $"{profile.Account.Name} · проект, редакция {profile.Revision}"
            : Current().Name;

        private static JavaScriptSerializer SettingsSerializer() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        private static ProjectProfile ReadProject(Document doc)
        {
            if (doc == null || !doc.IsValidObject || doc.IsFamilyDocument) return null;
            Schema schema = Schema.Lookup(ProjectSchemaId);
            if (schema == null) return null;
            var entries = new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>()
                .Select(storage => (Storage: storage, Entity: storage.GetEntity(schema)))
                .Where(entry => entry.Entity.IsValid()).Take(2).ToList();
            if (entries.Count == 0) return null;
            if (entries.Count > 1)
                throw new InvalidOperationException("В модели несколько общих профилей маркировки. Передайте BIM-координатору ID: " +
                    string.Join(", ", entries.Select(entry => RevitIds.IdOf(entry.Storage.Id))) + ".");
            var stored = entries[0];
            string json = stored.Entity.Get<string>("Settings");
            MarkingAccount account = ParseSettings(json, $"Общий профиль маркировки (ID {RevitIds.IdOf(stored.Storage.Id)})", true);
            return new ProjectProfile { Storage = stored.Storage.Id, Revision = stored.Entity.Get<int>("Revision"), Account = account };
        }

        internal static void PublishProject(IEnumerable<FamilySetting> families, JournalSettings journal)
        {
            if (HasProjectProfile) throw new InvalidOperationException("Общий профиль уже создан. Обновите настройки проекта.");
            var doc = _scope?.Document ?? throw new InvalidOperationException("Откройте проект Revit.");
            MarkingAccount local = ReadLocalAccount();
            RequireWritableProfile(local);
            string prefix = LevelKey(doc, "");
            Dictionary<string, string> Import(Dictionary<string, string> values) => values
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key.Substring(prefix.Length), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var account = new MarkingAccount
            {
                Name = local.Name,
                Families = families.ToList(),
                Journal = journal,
                LevelFloors = Import(local.LevelFloors),
                WorksetComments = Import(local.WorksetComments),
            };
            SaveProject(account);
        }

        private static MarkingAccount CopyAccount(MarkingAccount account)
        {
            var serializer = SettingsSerializer();
            MarkingAccount copy = serializer.Deserialize<MarkingAccount>(serializer.Serialize(account));
            copy.ReadReport = account.ReadReport;
            return copy;
        }

        private static void SaveProject(MarkingAccount account)
        {
            Document doc = _scope?.Document;
            if (doc == null || doc.IsFamilyDocument || doc.IsReadOnly)
                throw new InvalidOperationException("Для записи настроек откройте проект Revit с правом редактирования.");
            RequireWritableProfile(account);
            ProjectProfile expected = EffectiveProject;
            RequireWritableProfile(expected?.Account);
            account.SchemaVersion = CurrentSchemaVersion;
            account.Journal.Validate();
            account.Families = Clean(account.Families);
            account.LastMarking.Clear();
            var serializer = SettingsSerializer();
            string json = serializer.Serialize(account);
            if (expected != null && json == serializer.Serialize(expected.Account)) return;

            // При создании единственного профиля заимствуем уже существующий элемент модели.
            // Это предотвращает одновременное создание двух записей в разных локальных файлах.
            ElementId owner = expected?.Storage ?? doc.ProjectInformation?.Id;
            if (owner == null) throw new InvalidOperationException("В проекте недоступны сведения о проекте.");
            ModelEditAccess.Require(doc, new[] { owner });
            ProjectProfile actual = ReadProject(doc);
            RequireWritableProfile(actual?.Account);
            if (actual?.Storage != expected?.Storage || actual?.Revision != expected?.Revision)
                throw new InvalidOperationException("Настройки проекта изменились. Перечитайте модель и откройте настройки заново.");

            Schema schema = Schema.Lookup(ProjectSchemaId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(ProjectSchemaId);
                builder.SetSchemaName("AerBIMProjectMarkingProfile");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("Revision", typeof(int));
                builder.AddSimpleField("Settings", typeof(string));
                schema = builder.Finish();
            }

            int revision = checked((expected?.Revision ?? 0) + 1);
            ElementId storageId;
            using (var transaction = new Transaction(doc, "AerBIM: настройки маркировки проекта"))
            {
                if (transaction.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Не удалось открыть транзакцию настроек проекта.");
                var storage = expected == null ? DataStorage.Create(doc) : doc.GetElement(expected.Storage) as DataStorage;
                if (storage == null) throw new InvalidOperationException("Общий профиль удалён. Обновите модель Revit.");
                var entity = new Entity(schema);
                entity.Set("Revision", revision);
                entity.Set("Settings", json);
                storage.SetEntity(entity);
                if (expected == null)
                {
                    var creationMarker = new Entity(schema);
                    creationMarker.Set("Revision", revision);
                    doc.ProjectInformation.SetEntity(creationMarker);
                }
                storageId = storage.Id;
                if (transaction.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit не сохранил настройки проекта.");
            }
            _scope.Project = new ProjectProfile { Storage = storageId, Revision = revision, Account = account };
        }

        private static string PersonalSettingsPath()
        {
            Document doc = _scope?.Document;
            if (doc == null) return null;
            string identity;
            if (doc.IsModelInCloud)
            {
                ModelPath cloud = doc.GetCloudModelPath();
                identity = $"cloud:{cloud.GetProjectGUID()}:{cloud.GetModelGUID()}";
            }
            else if (doc.IsWorkshared && doc.GetWorksharingCentralModelPath() is ModelPath central)
                identity = ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
            else
                identity = string.IsNullOrWhiteSpace(doc.PathName) ? $"{doc.Title}|{doc.ProjectInformation?.UniqueId}" : doc.PathName;
            using (var sha = SHA256.Create())
                return Path.Combine(Folder, "personal", BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity.ToUpperInvariant()))).Replace("-", "") + ".json");
        }

        internal static Dictionary<string, string> ReadLastMarking()
        {
            string path = PersonalSettingsPath();
            if (path != null && File.Exists(path))
                return SettingsSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new Dictionary<string, string>();
            return ReadLocalAccount().LastMarking;
        }

        private static bool SavePersonal(Dictionary<string, string> values)
        {
            string path = PersonalSettingsPath();
            if (path == null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(pending, SettingsSerializer().Serialize(values));
                if (File.Exists(path)) File.Replace(pending, path, null);
                else File.Move(pending, path);
            }
            finally
            {
                if (File.Exists(pending)) File.Delete(pending);
            }
            return true;
        }
    }
}