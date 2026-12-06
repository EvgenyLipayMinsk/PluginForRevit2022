using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    internal static class ModelEditAccess
    {
        private sealed class DoNotWaitForCentral : ICentralLockedCallback
        {
            public bool ShouldWaitForLockAvailability() => false;
        }

        // Предпросмотр только читает локальный кэш разрешений. На записи доступ подтверждает checkout.
        internal static List<string> Check(Document doc, IEnumerable<ElementId> ids)
        {
            var elements = new HashSet<ElementId>(ids);
            bool shared = UsesCentral(doc);
            var errors = Inspect(doc, elements, shared);
            if (errors.Count > 0 || !shared) return errors;

            foreach (ElementId id in elements)
            {
                if (WorksharingUtils.GetCheckoutStatus(doc, id, out string owner) == CheckoutStatus.OwnedByOtherUser)
                    errors.Add(OwnershipError(id, owner));
            }
            return errors;
        }

        // Для прочитанных опорных данных проверяется только их актуальность.
        internal static List<string> CheckCurrent(Document doc, IEnumerable<ElementId> ids) =>
            Inspect(doc, new HashSet<ElementId>(ids), UsesCentral(doc));

        // Вызывать до Transaction. Revit может дополнительно заимствовать зависимые элементы группы.
        internal static void Require(Document doc, IEnumerable<ElementId> ids)
        {
            var elements = new HashSet<ElementId>(ids);
            bool shared = UsesCentral(doc);
            ThrowIfBlocked(Inspect(doc, elements, shared));
            if (!shared || elements.Count == 0) return;

            // Новые локальные элементы ещё не существуют в центральной модели.
            var centralIds = new HashSet<ElementId>(elements.Where(id =>
                WorksharingUtils.GetModelUpdatesStatus(doc, id) != ModelUpdatesStatus.NotYetInCentral));
            if (centralIds.Count == 0) return;

            ICollection<ElementId> checkedOut;
            try
            {
                using (var options = new TransactWithCentralOptions())
                {
                    options.SetLockCallback(new DoNotWaitForCentral());
                    checkedOut = WorksharingUtils.CheckoutElements(doc, centralIds, options);
                }
            }
            catch (Exception ex)
            {
                string list = string.Join(", ", centralIds.Take(10).Select(RevitIds.IdOf));
                throw new InvalidOperationException($"Не удалось получить доступ к элементам ID {list} в центральной модели. {ex.Message}", ex);
            }

            var errors = Inspect(doc, centralIds, true);
            var owned = new HashSet<ElementId>(checkedOut);
            foreach (ElementId id in centralIds.Where(id => !owned.Contains(id)))
            {
                WorksharingUtils.GetCheckoutStatus(doc, id, out string owner);
                errors.Add(OwnershipError(id, owner));
            }
            ThrowIfBlocked(errors);
        }

        private static bool UsesCentral(Document doc) => doc.IsWorkshared && !doc.IsDetached;

        private static List<string> Inspect(Document doc, IEnumerable<ElementId> ids, bool shared)
        {
            var errors = new List<string>();
            foreach (ElementId id in ids)
            {
                if (doc.GetElement(id) == null)
                {
                    errors.Add($"Элемент ID {RevitIds.IdOf(id)} отсутствует в модели.");
                    continue;
                }
                if (doc.IsReadOnly)
                {
                    errors.Add($"Элемент ID {RevitIds.IdOf(id)} недоступен: модель открыта только для чтения.");
                    continue;
                }
                if (!shared) continue;
                switch (WorksharingUtils.GetModelUpdatesStatus(doc, id))
                {
                    case ModelUpdatesStatus.UpdatedInCentral:
                        errors.Add($"Элемент ID {RevitIds.IdOf(id)} изменён в центральной модели. Выполните «Загрузить последние изменения» и повторите.");
                        break;
                    case ModelUpdatesStatus.DeletedInCentral:
                        errors.Add($"Элемент ID {RevitIds.IdOf(id)} удалён в центральной модели. Выполните «Загрузить последние изменения» и повторите.");
                        break;
                }
            }
            return errors;
        }

        private static string OwnershipError(ElementId id, string owner) =>
            string.IsNullOrWhiteSpace(owner) ? $"Revit не предоставил доступ к элементу ID {RevitIds.IdOf(id)}."
                : $"Элемент ID {RevitIds.IdOf(id)} занят пользователем «{owner}».";

        private static void ThrowIfBlocked(List<string> errors)
        {
            if (errors.Count > 0)
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors.Distinct().Take(20)));
        }
    }
}
