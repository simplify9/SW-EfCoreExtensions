using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace SW.EfCoreExtensions
{
    /// <summary>Lists every field an <see cref="AuditModel"/> can write, for a committed, diffable listing.</summary>
    internal static class AuditVocabulary
    {
        public static IReadOnlyList<AuditVocabularyEntry> Describe(ResolvedAuditModel model)
        {
            var lines = new List<AuditVocabularyEntry>();
            foreach (var entity in model.Entities.OrderBy(e => e.Configuration.Order))
            {
                var listing = new Listing(entity.Configuration, model.Configuration);
                foreach (var type in entity.EntityType.GetDerivedTypesInclusive())
                {
                    foreach (var property in type.GetDeclaredProperties().Concat(type == entity.EntityType ? type.GetProperties() : Enumerable.Empty<IProperty>()))
                        if (entity.IsAudited(property, model.Configuration))
                            listing.Add(property.Name, entity.Configuration.FieldName(property.Name), property.ClrType, property.IsNullable);
                    foreach (var navigation in type.GetDeclaredNavigations().Where(n => n.ForeignKey.IsOwnership && n.TargetEntityType.IsOwned()))
                        Owned(listing, entity, model, navigation, navigation.Name);
                }

                foreach (var path in entity.Configuration.With)
                {
                    var value = entity.EntityType.FindNavigation(path[..path.IndexOf('.')]).TargetEntityType.FindProperty(path[(path.IndexOf('.') + 1)..]);
                    listing.Add(path, entity.Configuration.FieldName(path), value.ClrType, true);
                }

                foreach (var member in entity.Configuration.Root == null ? Enumerable.Empty<ResolvedEntity>()
                             : model.Entities.Where(e => e.Paths.Any(p => p.Root == entity.Configuration.Root && e.IsMember(p))))
                    listing.Fields[member.Name + "Count"] = new AuditVocabularyEntry(null, null, null, "counts?");

                if (entity.Configuration.Root?.CreatedByImport == true)
                    foreach (var child in model.Entities.Where(e => e != entity && e.Paths.Any(p => p.Root == entity.Configuration.Root)))
                        listing.Fields[child.Name + "Count"] = new AuditVocabularyEntry(null, null, null, "integer?");

                foreach (var path in entity.Paths)
                {
                    var root = path.Root.Name;
                    var leading = entity.FieldsLeadingTo(path).ToList();
                    foreach (var name in entity.Names)
                        foreach (var (field, line) in listing.Fields.Where(f => !leading.Contains(f.Key)))
                            lines.Add(line with { Root = root, Entity = name, Field = field });
                    foreach (var (name, row) in listing.Rows)
                        foreach (var (field, line) in row.Fields)
                            lines.Add(line with { Root = root, Entity = name, Field = field });
                }
            }
            return lines.Distinct().ToList();
        }

        static void Owned(Listing listing, ResolvedEntity owner, ResolvedAuditModel model, INavigation navigation, string clrPrefix)
        {
            if (model.Find(navigation.TargetEntityType) != null) return; // listed as an entity of its own
            var configuration = model.Configuration;
            if (owner.Configuration.Ignored.Contains(clrPrefix)) return;
            var target = navigation.TargetEntityType;
            var path = navigation.IsCollection ? clrPrefix + "[]" : clrPrefix;
            foreach (var property in target.GetProperties())
            {
                if (property.IsPrimaryKey() || property.GetContainingForeignKeys().Any(fk => fk.IsOwnership)) continue;
                var clrPath = clrPrefix + "." + property.Name;
                if (configuration.IgnoredPropertyNames.Contains(property.Name) || owner.Configuration.Ignored.Contains(clrPath)) continue;
                var name = owner.Configuration.FieldName(clrPath);
                if (navigation.IsCollection)
                    name = owner.Configuration.FieldName(clrPrefix) + "[]." + name[(owner.Configuration.FieldName(clrPrefix).Length + 1)..];
                listing.Add(clrPath, name, property.ClrType, property.IsNullable);
            }
            foreach (var nested in target.GetNavigations().Where(n => n.ForeignKey.IsOwnership && n.TargetEntityType.IsOwned()))
                Owned(listing, owner, model, nested, path + "." + nested.Name);
        }

        /// <summary>One entity's fields, following the same rules <see cref="AuditFieldWriter"/> writes by.</summary>
        sealed class Listing
        {
            readonly AuditEntityConfiguration entity;
            readonly AuditModel model;

            public Listing(AuditEntityConfiguration entity, AuditModel model)
            {
                this.entity = entity;
                this.model = model;
            }

            public SortedDictionary<string, AuditVocabularyEntry> Fields { get; } = new(StringComparer.Ordinal);
            public SortedDictionary<string, Listing> Rows { get; } = new(StringComparer.Ordinal);

            public void Add(string clrPath, string name, Type type, bool nullable) =>
                Add(clrPath, name, type, nullable, entity.DepthOf(clrPath));

            void Add(string clrPath, string name, Type type, bool nullable, int depth)
            {
                entity.Rules.TryGetValue(clrPath, out var rule);
                type = rule?.TextType ?? type;
                if (rule?.Rows is { } rows)
                {
                    var row = Rows[rows.Name] = new Listing(entity, model);
                    foreach (var member in AuditFieldWriter.Properties(rows.RowType))
                        row.Member(clrPath + "[]." + member.Name, entity.RowFieldName(clrPath + "[]." + member.Name, member.Name), member.Name, member.PropertyType, 2);
                    return;
                }

                string kind = rule?.Secret == true ? "secret" : rule?.Summary == true ? "summary" : rule?.Kind;
                if (kind == null && Dictionary(type) is { } valueType)
                {
                    name += ".*";
                    kind = Kind(valueType);
                    nullable = true;
                }
                else if (kind == null && depth > 0 && Kind(type) == "object")
                {
                    foreach (var member in AuditFieldWriter.Properties(type))
                        Member(clrPath + "." + member.Name, entity.FieldNames.TryGetValue(clrPath + "." + member.Name, out var pinned) ? pinned : name + "." + Naming.Camel(member.Name),
                            member.Name, member.PropertyType, depth - 1);
                    return;
                }
                else if (kind == null && rule?.Depth > 0 && type == typeof(string))
                {
                    name += ".*"; // JSON text: its members aren't known here
                    kind = "object";
                }

                Fields[name] = new AuditVocabularyEntry(null, null, null, (kind ?? Kind(type)) + (nullable ? "?" : ""))
                {
                    Currency = rule?.CurrencyPath == null ? null : entity.FieldName(rule.CurrencyPath),
                    Reference = rule?.Reference,
                    StaffOnly = rule?.StaffOnly == true,
                    Derived = rule?.Derived == true,
                    IsLabel = entity.LabelProperties.Count == 1 && entity.LabelProperties[0] == clrPath,
                };
            }

            /// <summary>A member of a JSON value. It may always be missing, so it is always nullable.</summary>
            void Member(string clrPath, string name, string key, Type type, int depth)
            {
                if (entity.Ignored.Contains(clrPath)) return;
                if (model.SecretKey?.Invoke(key) == true)
                    Fields[name] = new AuditVocabularyEntry(null, null, null, "secret?");
                else
                    Add(clrPath, name, type, true, depth);
            }
        }

        static Type Dictionary(Type type)
        {
            var map = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                ? type
                : type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
            return map?.GetGenericArguments()[1];
        }

        internal static string Kind(Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            if (t == typeof(string)) return "string";
            if (t == typeof(bool)) return "boolean";
            if (t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort)
                || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong)) return "integer";
            if (t == typeof(decimal) || t == typeof(double) || t == typeof(float)) return "number";
            if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return "datetime";
            if (t == typeof(DateOnly)) return "date";
            if (t == typeof(TimeSpan) || t == typeof(TimeOnly)) return "time";
            if (t == typeof(Guid)) return "uuid";
            if (t.IsEnum) return "enum";
            if (t == typeof(byte[])) return "bytes";
            if (Dictionary(t) is { } value) return $"map<{Kind(value)}>";
            if (typeof(IEnumerable).IsAssignableFrom(t))
            {
                var element = t.IsArray
                    ? t.GetElementType()
                    : t.GetInterfaces().Concat(new[] { t })
                        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                        ?.GetGenericArguments()[0];
                return $"list<{(element == null ? "object" : Kind(element))}>";
            }
            return "object";
        }
    }
}
