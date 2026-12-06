using System;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    /// <summary>
    /// «Комментарии» — ключ линии и системы. Единое правило сравнения: без пробелов по краям
    /// и без учёта регистра; внутренние пробелы и регистр в модели не меняются.
    /// </summary>
    internal static class CommentsKey
    {
        /// <summary>«Комментарии» элемента без пробелов по краям; пустая строка, если параметра или значения нет.</summary>
        internal static string Of(Element element) =>
            element?.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString()?.Trim() ?? "";

        internal static bool Same(string a, string b) =>
            string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);

        /// <summary>«Комментарии» элемента равны заданному значению.</summary>
        internal static bool Matches(Element element, string comments) => Same(Of(element), comments);
    }
}
