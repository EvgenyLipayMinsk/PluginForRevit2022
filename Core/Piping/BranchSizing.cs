using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>Строка гидравлической таблицы: число оросителей на участке рядка → Ду.</summary>
    internal sealed class BranchSizingRow
    {
        public int From { get; set; }
        public int To { get; set; }
        /// <summary>Необязательные границы длины ветки, мм (для строк «1 ороситель, длина менее/более 1 м»).</summary>
        public double? MinLengthMm { get; set; }
        public double? MaxLengthMm { get; set; }
        public double DnMm { get; set; }
        public string Gost { get; set; }
        /// <summary>Необязательный тип трубы Revit для этого Ду.</summary>
        public string PipeType { get; set; }

        public bool Fits(int count, double lengthMm) =>
            count >= From && count <= To &&
            (MinLengthMm == null || lengthMm >= MinLengthMm.Value) &&
            (MaxLengthMm == null || lengthMm < MaxLengthMm.Value);

        public Dictionary<string, object> ToResult() => new Dictionary<string, object>
        {
            ["from"] = From, ["to"] = To, ["minLengthMm"] = MinLengthMm, ["maxLengthMm"] = MaxLengthMm,
            ["dnMm"] = DnMm, ["gost"] = Gost, ["pipeType"] = PipeType,
        };
    }

    internal sealed class BranchSizingTable
    {
        public int Revision { get; set; }
        public List<BranchSizingRow> Rows { get; set; } = new List<BranchSizingRow>();

        /// <summary>Строка для участка; null, если таблица участок не покрывает.</summary>
        public BranchSizingRow Find(int count, double lengthMm) => Rows.FirstOrDefault(r => r.Fits(count, lengthMm));

        public void Validate()
        {
            if (Rows.Count == 0) throw new ArgumentException("Таблица Ду пуста.");
            foreach (BranchSizingRow r in Rows)
            {
                if (r.From < 1 || r.To < r.From) throw new ArgumentException($"Строка {r.From}–{r.To}: неверный диапазон числа оросителей.");
                if (!(r.DnMm > 0)) throw new ArgumentException($"Строка {r.From}–{r.To}: Ду должен быть больше 0.");
                if (r.MinLengthMm < 0 || r.MaxLengthMm <= 0 || (r.MinLengthMm != null && r.MaxLengthMm != null && r.MaxLengthMm <= r.MinLengthMm))
                    throw new ArgumentException($"Строка {r.From}–{r.To}: неверные границы длины.");
            }
            // Две строки не должны давать разный Ду одному участку.
            for (int i = 0; i < Rows.Count; i++)
                for (int j = i + 1; j < Rows.Count; j++)
                {
                    BranchSizingRow a = Rows[i], b = Rows[j];
                    bool counts = a.From <= b.To && b.From <= a.To;
                    double aMin = a.MinLengthMm ?? 0, aMax = a.MaxLengthMm ?? double.MaxValue;
                    double bMin = b.MinLengthMm ?? 0, bMax = b.MaxLengthMm ?? double.MaxValue;
                    if (counts && aMin < bMax && bMin < aMax)
                        throw new ArgumentException($"Строки {a.From}–{a.To} и {b.From}–{b.To} пересекаются.");
                }
        }
    }

    /// <summary>
    /// Гидравлическая таблица Ду отводов проекта. Хранится в модели (Extensible Storage), своя у каждого проекта.
    /// Шаблон ниже — пример из проекта АПТ подземной части; в проекте он не действует, пока его не запишут.
    /// </summary>
    internal static class BranchSizing
    {
        private static readonly Guid SchemaId = new Guid("6A0E2C55-3D7B-4F2E-9B8A-51C4E7D2A913");
        private const string SchemaName = "AerBIMBranchSizing";

        internal static BranchSizingTable Template() => new BranchSizingTable
        {
            Rows = new List<BranchSizingRow>
            {
                new BranchSizingRow { From = 1, To = 1, MaxLengthMm = 1000, DnMm = 20, Gost = "ГОСТ 3262" },
                new BranchSizingRow { From = 1, To = 1, MinLengthMm = 1000, DnMm = 25, Gost = "ГОСТ 3262" },
                new BranchSizingRow { From = 2, To = 3, DnMm = 32, Gost = "ГОСТ 3262" },
                new BranchSizingRow { From = 4, To = 4, DnMm = 40, Gost = "ГОСТ 3262" },
                new BranchSizingRow { From = 5, To = 10, DnMm = 50, Gost = "ГОСТ 10704" },
                new BranchSizingRow { From = 11, To = 15, DnMm = 65, Gost = "ГОСТ 10704" },
                new BranchSizingRow { From = 16, To = 20, DnMm = 80, Gost = "ГОСТ 10704" },
                new BranchSizingRow { From = 21, To = 30, DnMm = 100, Gost = "ГОСТ 10704" },
            },
        };

        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        private static List<(DataStorage Storage, Entity Entity)> Entries(Document doc)
        {
            Schema schema = Schema.Lookup(SchemaId);
            if (schema == null || doc == null || doc.IsFamilyDocument) return new List<(DataStorage, Entity)>();
            return new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>()
                .Select(s => (Storage: s, Entity: s.GetEntity(schema))).Where(x => x.Entity.IsValid()).ToList();
        }

        /// <summary>Таблица проекта; null, если проектировщик её ещё не записал.</summary>
        internal static BranchSizingTable Read(Document doc)
        {
            var entries = Entries(doc);
            if (entries.Count == 0) return null;
            if (entries.Count > 1)
                throw new InvalidOperationException("В модели несколько таблиц Ду отводов. ID: " +
                    string.Join(", ", entries.Select(e => RevitIds.IdOf(e.Storage.Id))) + ".");
            var entry = entries[0];
            BranchSizingTable table;
            try { table = Serializer().Deserialize<BranchSizingTable>(entry.Entity.Get<string>("Table")); }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Таблица Ду отводов (ID {RevitIds.IdOf(entry.Storage.Id)}) повреждена: {ex.Message}");
            }
            table.Revision = entry.Entity.Get<int>("Revision");
            return table;
        }

        internal static Dictionary<string, object> Get(Document doc)
        {
            BranchSizingTable table = Read(doc);
            return new Dictionary<string, object>
            {
                ["stored"] = table != null,
                ["revision"] = table?.Revision ?? 0,
                ["rows"] = table?.Rows.Select(r => r.ToResult()).ToList(),
                ["template"] = Template().Rows.Select(r => r.ToResult()).ToList(),
                ["summary"] = table == null
                    ? "Таблица Ду отводов в проекте не задана. Шаблон приведён для примера и не действует, пока его не записать set_branch_sizing."
                    : $"Таблица Ду отводов проекта, редакция {table.Revision}, строк {table.Rows.Count}.",
            };
        }

        /// <summary>Записывает таблицу в модель. useTemplate берёт шаблон; иначе rows. По умолчанию предпросмотр.</summary>
        internal static Dictionary<string, object> Set(Document doc, List<BranchSizingRow> rows, bool useTemplate, int? expectedRevision, bool dryRun)
        {
            if (doc == null || doc.IsFamilyDocument) throw new InvalidOperationException("Откройте проект Revit.");
            if (useTemplate == (rows != null && rows.Count > 0))
                throw new ArgumentException("Передайте либо rows, либо useTemplate=true.");
            var table = useTemplate ? Template() : new BranchSizingTable { Rows = rows };
            table.Rows = table.Rows.OrderBy(r => r.From).ThenBy(r => r.MinLengthMm ?? 0).ToList();
            table.Validate();

            var entries = Entries(doc);
            if (entries.Count > 1) throw new InvalidOperationException("В модели несколько таблиц Ду отводов, запись остановлена.");
            BranchSizingTable current = entries.Count == 0 ? null : Read(doc);
            int revision = current?.Revision ?? 0;
            if (expectedRevision != null && expectedRevision.Value != revision)
                throw new InvalidOperationException($"Таблица изменилась: ожидалась редакция {expectedRevision}, в модели {revision}.");

            var result = new Dictionary<string, object>
            {
                ["dryRun"] = dryRun,
                ["previousRevision"] = revision,
                ["rows"] = table.Rows.Select(r => r.ToResult()).ToList(),
            };
            if (dryRun)
            {
                result["summary"] = $"Предпросмотр: таблица из {table.Rows.Count} строк. Для записи передайте dryRun=false.";
                return result;
            }
            if (doc.IsReadOnly) throw new InvalidOperationException("Модель открыта только для чтения.");

            ElementId owner = entries.Count == 0 ? doc.ProjectInformation?.Id : entries[0].Storage.Id;
            if (owner == null) throw new InvalidOperationException("В проекте недоступны сведения о проекте.");
            ModelEditAccess.Require(doc, new[] { owner });

            Schema schema = Schema.Lookup(SchemaId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(SchemaId);
                builder.SetSchemaName(SchemaName);
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("Revision", typeof(int));
                builder.AddSimpleField("Table", typeof(string));
                schema = builder.Finish();
            }
            int next = checked(revision + 1);
            string json = Serializer().Serialize(new BranchSizingTable { Rows = table.Rows });
            using (var tx = ModelTransaction.Start(doc, "AerBIM: таблица Ду отводов"))
            {
                DataStorage storage = entries.Count == 0 ? DataStorage.Create(doc) : entries[0].Storage;
                var entity = new Entity(schema);
                entity.Set("Revision", next);
                entity.Set("Table", json);
                storage.SetEntity(entity);
                tx.Commit();
                result["storageId"] = RevitIds.IdOf(storage.Id);
            }
            result["revision"] = next;
            result["summary"] = $"Таблица Ду отводов записана в модель, редакция {next}.";
            return result;
        }

        internal static List<BranchSizingRow> ParseRows(IEnumerable<(int? From, int? To, double? MinLen, double? MaxLen, double? Dn, string Gost, string PipeType)> raw) =>
            raw?.Select(r => new BranchSizingRow
            {
                From = r.From ?? throw new ArgumentException("В строке таблицы нет from."),
                To = r.To ?? r.From.Value,
                MinLengthMm = r.MinLen,
                MaxLengthMm = r.MaxLen,
                DnMm = r.Dn ?? throw new ArgumentException("В строке таблицы нет dnMm."),
                Gost = string.IsNullOrWhiteSpace(r.Gost) ? null : r.Gost.Trim(),
                PipeType = string.IsNullOrWhiteSpace(r.PipeType) ? null : r.PipeType.Trim(),
            }).ToList();

        internal static string Format(double dn) => dn.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
