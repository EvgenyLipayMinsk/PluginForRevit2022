using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace PluginForRevit2022.Core
{
    /// <summary>
    /// Различия API между версиями Revit в одном месте.
    /// Группы параметров (палитра свойств): в 2021 — перечисление BuiltInParameterGroup,
    /// с 2022 — ForgeTypeId (GroupTypeId).
    /// </summary>
    internal static class RevitCompat
    {
        /// <summary>Группа параметров: ключ (data), подпись, строковый id и «родное» значение API.</summary>
        internal sealed class Group
        {
            public string Key { get; set; }
            public string Label { get; set; }
            public string Id { get; set; }
#if REVIT2021
            public BuiltInParameterGroup Native { get; set; }
#else
            public ForgeTypeId Native { get; set; }
#endif
        }

        public static List<Group> AllGroups()
        {
            var result = new List<Group>();
#if REVIT2021
            foreach (BuiltInParameterGroup g in Enum.GetValues(typeof(BuiltInParameterGroup)).Cast<BuiltInParameterGroup>().Distinct())
            {
                if (g == BuiltInParameterGroup.INVALID)
                {
                    result.Add(new Group { Key = "other", Label = "Прочее", Id = g.ToString(), Native = g });
                    continue;
                }
                string label;
                try { label = LabelUtils.GetLabelFor(g); } catch { continue; }
                if (string.IsNullOrEmpty(label)) continue;
                string name = g.ToString();
                result.Add(new Group
                {
                    Key = (name.StartsWith("PG_") ? name.Substring(3) : name).ToLowerInvariant(),
                    Label = label,
                    Id = name,
                    Native = g,
                });
            }
#else
            result.Add(new Group { Key = "other", Label = "Прочее", Id = string.Empty, Native = new ForgeTypeId(string.Empty) });
            foreach (ForgeTypeId id in ParameterUtils.GetAllBuiltInGroups())
            {
                string label;
                try { label = LabelUtils.GetLabelForGroup(id); } catch { continue; }
                result.Add(new Group { Key = GroupKey(id), Label = label, Id = id.TypeId, Native = id });
            }
#endif
            return result.GroupBy(g => g.Id).Select(g => g.First()).ToList();
        }

#if !REVIT2021
        /// <summary>«autodesk.parameter.group:data-1.0.0» → «data».</summary>
        private static string GroupKey(ForgeTypeId id)
        {
            string typeId = id.TypeId ?? string.Empty;
            int colon = typeId.LastIndexOf(':');
            string key = colon >= 0 ? typeId.Substring(colon + 1) : typeId;
            int dash = key.LastIndexOf('-');
            return dash > 0 ? key.Substring(0, dash) : key;
        }
#endif

        public static string GroupLabel(Definition definition)
        {
            try
            {
#if REVIT2021
                BuiltInParameterGroup g = definition.ParameterGroup;
                return g == BuiltInParameterGroup.INVALID ? "Прочее" : LabelUtils.GetLabelFor(g);
#else
                ForgeTypeId group = definition.GetGroupTypeId();
                return group == null || string.IsNullOrEmpty(group.TypeId) ? "Прочее" : LabelUtils.GetLabelForGroup(group);
#endif
            }
            catch
            {
                return null;
            }
        }

        public static bool Insert(BindingMap map, Definition definition, Binding binding, Group group) =>
            map.Insert(definition, binding, group.Native);

        /// <summary>Обновляет привязку, сохраняя текущую группу параметра.</summary>
        public static bool ReInsertKeepGroup(BindingMap map, InternalDefinition definition, Binding binding) =>
#if REVIT2021
            map.ReInsert(definition, binding, definition.ParameterGroup);
#else
            map.ReInsert(definition, binding, definition.GetGroupTypeId());
#endif

        public static FamilyParameter AddFamilyParameter(FamilyManager manager, ExternalDefinition definition, Group group, bool isInstance) =>
            manager.AddParameter(definition, group.Native, isInstance);

        /// <summary>Тип данных определения параметра (spec).</summary>
        public static ForgeTypeId DataType(Definition definition)
        {
#if REVIT2021
            return definition.GetSpecTypeId();
#else
            return definition.GetDataType();
#endif
        }

        /// <summary>Тип хранения значения по определению параметра (когда нет элемента-образца).</summary>
        public static StorageType StorageOf(Definition definition)
        {
#if REVIT2021
#pragma warning disable CS0618 // ParameterType устарел в 2022+, но в 2021 — основной способ
            switch (definition.ParameterType)
            {
                case ParameterType.Text:
                case ParameterType.URL:
                case ParameterType.MultilineText:
                    return StorageType.String;
                case ParameterType.YesNo:
                case ParameterType.Integer:
                    return StorageType.Integer;
                case ParameterType.Invalid:
                    return StorageType.String;
                case ParameterType.FamilyType:
                case ParameterType.Material:
                    return StorageType.ElementId;
                default:
                    return StorageType.Double;
            }
#pragma warning restore CS0618
#else
            ForgeTypeId spec = definition.GetDataType();
            if (spec == null || string.IsNullOrEmpty(spec.TypeId)) return StorageType.String;
            if (spec == SpecTypeId.String.Text || spec == SpecTypeId.String.MultilineText || spec == SpecTypeId.String.Url) return StorageType.String;
            if (spec == SpecTypeId.Boolean.YesNo || spec == SpecTypeId.Int.Integer) return StorageType.Integer;
            if (Category.IsBuiltInCategory(spec) || spec == SpecTypeId.Reference.Material) return StorageType.ElementId;
            if (UnitUtils.IsMeasurableSpec(spec) || spec == SpecTypeId.Number) return StorageType.Double;
            return StorageType.String;
#endif
        }

        /// <summary>Подпись типа данных параметра ФОП (Текст, Длина, …).</summary>
        public static string SpecLabel(ExternalDefinition definition)
        {
            ForgeTypeId spec = null;
            try
            {
#if REVIT2021
                spec = definition.GetSpecTypeId();
#else
                spec = definition.GetDataType();
#endif
                return spec == null ? null : LabelUtils.GetLabelForSpec(spec);
            }
            catch
            {
                return spec?.TypeId;
            }
        }

        internal static int WorksetNumber(WorksetId id) => id.IntegerValue;

        internal static IEnumerable<LinkElementId> TaggedElements(IndependentTag tag)
        {
#if REVIT2021
            LinkElementId id = tag.TaggedElementId;
            if (id != null && (id.HostElementId != ElementId.InvalidElementId || id.LinkedElementId != ElementId.InvalidElementId))
                yield return id;
#else
            foreach (LinkElementId id in tag.GetTaggedElementIds()) yield return id;
#endif
        }

        internal static IEnumerable<ElementId> TaggedLocalElements(IndependentTag tag)
        {
#if REVIT2021
            ElementId id = tag.TaggedLocalElementId;
            if (id != ElementId.InvalidElementId) yield return id;
#else
            foreach (ElementId id in tag.GetTaggedLocalElementIds()) yield return id;
#endif
        }

        internal static void RequirePdfExport()
        {
#if REVIT2021
            throw new NotSupportedException("В Revit 2021 нет API экспорта в PDF. Используйте печать или DWG.");
#endif
        }

        internal static bool IsDarkRibbon()
        {
#if REVIT2024
            try { return UIThemeManager.CurrentTheme == UITheme.Dark; }
            catch (Exception ex) { PluginLog.Warn("ribbon.theme", ex.Message); }
#endif
            return false;
        }

        internal static Action SubscribeSelectionTracking(UIApplication app, Action<IEnumerable<ElementId>> changed, Action idle)
        {
#if REVIT2023 || REVIT2024
            EventHandler<Autodesk.Revit.UI.Events.SelectionChangedEventArgs> handler = (_, args) => changed(args.GetSelectedElements());
            app.SelectionChanged += handler;
            return () => app.SelectionChanged -= handler;
#else
            EventHandler<Autodesk.Revit.UI.Events.IdlingEventArgs> handler = (_, args) => idle();
            app.Idling += handler;
            return () => app.Idling -= handler;
#endif
        }

        internal static FilterRule StringFilterRule(string op, ElementId pid, string value)
        {
#if REVIT2021 || REVIT2022
            switch (op)
            {
                case "equals": return ParameterFilterRuleFactory.CreateEqualsRule(pid, value, false);
                case "not_equals": return ParameterFilterRuleFactory.CreateNotEqualsRule(pid, value, false);
                case "contains": return ParameterFilterRuleFactory.CreateContainsRule(pid, value, false);
                case "not_contains": return ParameterFilterRuleFactory.CreateNotContainsRule(pid, value, false);
                case "begins_with": return ParameterFilterRuleFactory.CreateBeginsWithRule(pid, value, false);
                case "not_begins_with": return ParameterFilterRuleFactory.CreateNotBeginsWithRule(pid, value, false);
                case "ends_with": return ParameterFilterRuleFactory.CreateEndsWithRule(pid, value, false);
                case "not_ends_with": return ParameterFilterRuleFactory.CreateNotEndsWithRule(pid, value, false);
                case "greater": return ParameterFilterRuleFactory.CreateGreaterRule(pid, value, false);
                case "less": return ParameterFilterRuleFactory.CreateLessRule(pid, value, false);
            }
#else
            switch (op)
            {
                case "equals": return ParameterFilterRuleFactory.CreateEqualsRule(pid, value);
                case "not_equals": return ParameterFilterRuleFactory.CreateNotEqualsRule(pid, value);
                case "contains": return ParameterFilterRuleFactory.CreateContainsRule(pid, value);
                case "not_contains": return ParameterFilterRuleFactory.CreateNotContainsRule(pid, value);
                case "begins_with": return ParameterFilterRuleFactory.CreateBeginsWithRule(pid, value);
                case "not_begins_with": return ParameterFilterRuleFactory.CreateNotBeginsWithRule(pid, value);
                case "ends_with": return ParameterFilterRuleFactory.CreateEndsWithRule(pid, value);
                case "not_ends_with": return ParameterFilterRuleFactory.CreateNotEndsWithRule(pid, value);
                case "greater": return ParameterFilterRuleFactory.CreateGreaterRule(pid, value);
                case "less": return ParameterFilterRuleFactory.CreateLessRule(pid, value);
            }
#endif
            throw new ArgumentException($"Оператор «{op}» не подходит для текста: equals, not_equals, contains, not_contains, begins_with, ends_with, has_value, has_no_value.");
        }

        internal static void ExportPdf(Document doc, List<ViewSheet> sheets, string folder, bool combine, Func<string, string> safeFileName)
        {
#if REVIT2021
            throw new NotSupportedException("В Revit 2021 нет API экспорта в PDF.");
#else
            if (combine)
            {
                var options = new PDFExportOptions { Combine = true, FileName = safeFileName(doc.Title) };
                if (!doc.Export(folder, sheets.Select(s => s.Id).ToList(), options)) throw new InvalidOperationException("Revit не выгрузил PDF.");
                return;
            }
            foreach (ViewSheet sheet in sheets)
            {
                var options = new PDFExportOptions { Combine = true, FileName = safeFileName($"{sheet.SheetNumber} - {sheet.Name}") };
                if (!doc.Export(folder, new List<ElementId> { sheet.Id }, options)) throw new InvalidOperationException($"Revit не выгрузил лист {sheet.SheetNumber}.");
            }
#endif
        }

#if REVIT2021
        internal const bool SupportsPipeTagRotation = false;
        internal const bool SupportsMultiReferenceTags = false;
#else
        internal const bool SupportsPipeTagRotation = true;
        internal const bool SupportsMultiReferenceTags = true;
#endif

        /// <summary>Категории приборов, к которым идут ответвления труб; OST_FireProtection появилась в Revit 2022.</summary>
        internal static readonly BuiltInCategory[] PipeDeviceCategories =
        {
            BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Sprinklers,
            BuiltInCategory.OST_SpecialityEquipment, BuiltInCategory.OST_ElectricalEquipment,
#if !REVIT2021
            BuiltInCategory.OST_FireProtection,
#endif
        };

        internal static IndependentTag CreatePipeTag(Document doc, ElementId typeId, ElementId viewId,
            Element pipe, XYZ head, double rotation, bool riser)
        {
            TagOrientation orientation = TagOrientation.Horizontal;
            if (!riser && Math.Abs(rotation) > 1e-9)
            {
#if REVIT2021
                if (Math.Abs(Math.Sin(rotation)) > Math.Abs(Math.Cos(rotation))) orientation = TagOrientation.Vertical;
#else
                orientation = TagOrientation.AnyModelDirection;
#endif
            }
            return IndependentTag.Create(doc, typeId, viewId, new Reference(pipe), false, orientation, head);
        }

        internal static IReadOnlyList<XYZ> AnnotationTagEnds(IndependentTag tag)
        {
            if (!tag.HasLeader || tag.LeaderEndCondition != LeaderEndCondition.Free)
                return Array.Empty<XYZ>();
#if REVIT2021
            return new[] { tag.LeaderEnd };
#else
            return AnnotationVisibleTagReferences(tag).Select(tag.GetLeaderEnd).ToList();
#endif
        }

#if !REVIT2021
        private static IEnumerable<Reference> AnnotationVisibleTagReferences(IndependentTag tag)
        {
#if REVIT2022
            return tag.GetTaggedReferences();
#else
            return tag.GetTaggedReferences().Where(tag.IsLeaderVisible);
#endif
        }
#endif

        internal static void MoveAnnotationTag(IndependentTag tag, XYZ head, bool addLeader, View view)
        {
            var ends = AnnotationTagEnds(tag);
            if (addLeader)
            {
                tag.TagOrientation = TagOrientation.Horizontal;
                tag.HasLeader = true;
            }
            tag.TagHeadPosition = head;
            if (!tag.HasLeader) return;
            XYZ right = view.RightDirection;
            XYZ up = view.UpDirection;
            XYZ Elbow(XYZ old) => head + up * (old - head).DotProduct(up) + right * ((old - head).DotProduct(right) * 0.5);
#if REVIT2021
            if (ends.Count > 0) tag.LeaderEnd = ends[0];
            if (tag.HasElbow) tag.LeaderElbow = Elbow(tag.LeaderElbow);
#else
            int index = 0;
            foreach (Reference reference in AnnotationVisibleTagReferences(tag))
            {
                if (index < ends.Count) tag.SetLeaderEnd(reference, ends[index]);
                if (tag.HasLeaderElbow(reference))
                    tag.SetLeaderElbow(reference, Elbow(tag.GetLeaderElbow(reference)));
                index++;
            }
#endif
        }

        /// <summary>
        /// Выноски марки. Revit 2022+: AddReferences добавляет остальные трубы (перегрузки Create со списком ссылок нет ни в одном SDK),
        /// SetLeaderEnd(Reference, XYZ) задаёт конец каждой выноски. Revit 2021: одна труба и свойство LeaderEnd.
        /// Возвращает число труб, оставшихся в марке (в 2021 всегда 1).
        /// </summary>
        internal static int ConfigurePipeTagLeaders(IndependentTag tag, IList<Element> pipes, IReadOnlyDictionary<long, XYZ> leaderEnds)
        {
#if REVIT2021
            tag.HasLeader = true;
            if (tag.CanLeaderEndConditionBeAssigned(LeaderEndCondition.Free)) tag.LeaderEndCondition = LeaderEndCondition.Free;
            if (leaderEnds.TryGetValue(RevitIds.IdOf(pipes[0].Id), out XYZ end)) tag.LeaderEnd = end;
            return 1;
#else
            if (pipes.Count > 1) tag.AddReferences(pipes.Skip(1).Select(pipe => new Reference(pipe)).ToList());
            tag.HasLeader = true;
            if (tag.CanLeaderEndConditionBeAssigned(LeaderEndCondition.Free)) tag.LeaderEndCondition = LeaderEndCondition.Free;
            foreach (Reference reference in tag.GetTaggedReferences())
                if (leaderEnds.TryGetValue(RevitIds.IdOf(reference.ElementId), out XYZ end))
                    tag.SetLeaderEnd(reference, end);
            return tag.GetTaggedReferences().Count;
#endif
        }

        internal static double PipeTagRotation(IndependentTag tag)
        {
#if REVIT2021
            return 0;
#else
            return tag.TagOrientation == TagOrientation.AnyModelDirection ? tag.RotationAngle : 0;
#endif
        }

        internal static void SetPipeTagRotation(IndependentTag tag, double rotation, bool riser)
        {
#if !REVIT2021
            if (!riser && tag.TagOrientation == TagOrientation.AnyModelDirection)
                tag.RotationAngle = rotation;
#endif
        }
    }
}
