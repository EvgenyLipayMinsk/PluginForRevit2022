using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core.Piping
{
    internal sealed class PipeAnnotationRecovery
    {
        private ElementId _viewId, _typeId;
        private string _view, _type;
        private XYZ _start, _end;
        private readonly List<string> _references = new List<string>();
        private readonly List<object> _related = new List<object>();
        private string _snapshotError;

        public long Id { get; private set; }

        internal static bool IsSupported(Element element) =>
            element is Dimension || element is TextNote || element is IndependentTag || element is SpatialElementTag;

        internal static PipeAnnotationRecovery Capture(Document doc, Element element)
        {
            var snapshot = new PipeAnnotationRecovery
            {
                Id = RevitIds.IdOf(element.Id),
                _viewId = element.OwnerViewId,
                _typeId = element.GetTypeId(),
            };
            snapshot._view = doc.GetElement(snapshot._viewId)?.Name;
            snapshot._type = doc.GetElement(snapshot._typeId)?.Name ?? element.Category?.Name;
            try
            {
                if (element is Dimension dimension)
                {
                    if (dimension.References != null)
                    {
                        foreach (Reference reference in dimension.References)
                        {
                            snapshot._related.Add(Related(reference.ElementId, reference.LinkedElementId));
                            snapshot._references.Add(reference.ConvertToStableRepresentation(doc));
                        }
                    }
                    if (!(dimension is SpotDimension) && dimension.Curve is Line line)
                    {
                        snapshot._start = line.IsBound ? line.GetEndPoint(0) : line.Origin - line.Direction;
                        snapshot._end = line.IsBound ? line.GetEndPoint(1) : line.Origin + line.Direction;
                    }
                }
                else if (element is IndependentTag tag)
                {
                    foreach (LinkElementId target in RevitCompat.TaggedElements(tag))
                        snapshot._related.Add(Related(target.HostElementId == ElementId.InvalidElementId
                            ? target.LinkInstanceId : target.HostElementId, target.LinkedElementId));
                }
            }
            catch (Exception ex)
            {
                snapshot._snapshotError = "Не удалось сохранить опоры: " + ex.Message;
            }
            return snapshot;
        }

        private static object Related(ElementId id, ElementId linkedId) => new
        {
            elementId = RevitIds.IdOf(id),
            linkedElementId = linkedId == ElementId.InvalidElementId ? (long?)null : RevitIds.IdOf(linkedId),
        };

        internal object Restore(Document doc, List<string> warnings)
        {
            long? restoredId = null;
            string detail = _snapshotError;
            if (detail == null && _start != null && _references.Count >= 2 &&
                doc.GetElement(_viewId) is View view && doc.GetElement(_typeId) is DimensionType type)
            {
                try
                {
                    using (ViewSession.Open(doc, view))
                    using (var transaction = ModelTransaction.Start(doc, "AerBIM: восстановление размера"))
                    {
                        var collector = new WarningCollector();
                        transaction.SetFailuresPreprocessor(collector, silent: true);
                        var references = new ReferenceArray();
                        foreach (string reference in _references)
                            references.Append(Reference.ParseFromStableRepresentation(doc, reference));
                        using (Line line = Line.CreateBound(_start, _end))
                        {
                            Dimension dimension = doc.Create.NewDimension(view, line, references, type);
                            if (dimension == null)
                                throw new InvalidOperationException("Revit не создал размер.");
                            long id = RevitIds.IdOf(dimension.Id);
                            transaction.Commit();
                            restoredId = id;
                        }
                    }
                }
                catch (Exception ex)
                {
                    detail = ex.Message;
                }
            }
            if (!restoredId.HasValue)
            {
                detail = detail ?? "Исходный тип аннотации или её опоры недоступны для восстановления.";
                warnings.Add($"Вид «{_view ?? "не определён"}»: восстановите аннотацию {Id} ({_type}). {detail}");
            }
            return new
            {
                id = Id,
                viewId = RevitIds.IdOf(_viewId),
                view = _view,
                typeId = RevitIds.IdOf(_typeId),
                type = _type,
                relatedElements = _related,
                status = restoredId.HasValue ? "restored" : "deleted",
                restoredId,
                message = detail,
            };
        }
    }
}

