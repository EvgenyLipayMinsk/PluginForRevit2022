using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace PluginForRevit2022.Core.Annotations
{
    internal static class AnnotationMark
    {
        private static readonly Guid SchemaId = new Guid("1ef83e2a-8be8-4eb6-b396-5307de42b7cb");
        private const int Version = 1;

        public static bool IsPlaced(Element element)
        {
            Schema schema = Schema.Lookup(SchemaId);
            return element != null && schema != null && element.GetEntity(schema).IsValid();
        }

        public static void Set(Element element, string source)
        {
            var schema = Schema.Lookup(SchemaId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(SchemaId);
                builder.SetSchemaName("AerBIMPlacedAnnotation");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("Source", typeof(string));
                builder.AddSimpleField("Version", typeof(int));
                schema = builder.Finish();
            }
            var entity = new Entity(schema);
            entity.Set("Source", source);
            entity.Set("Version", Version);
            element.SetEntity(entity);
        }
    }
}
