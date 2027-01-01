using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace SW.EfCoreExtensions
{
    /// <summary>A JSON list compared row by row (<c>Json(x =&gt; x.Rows, "row", r =&gt; r.Code)</c>).</summary>
    internal sealed class AuditRowsRule
    {
        public string Name { get; private init; }
        public int Limit { get; private init; }
        public Type RowType { get; private init; }
        public Func<object, IReadOnlyList<object>> Read { get; private init; }
        public Func<object, IReadOnlyDictionary<string, object>> Key { get; private init; }
        public Func<object, string> Label { get; private init; }

        public static AuditRowsRule For<TRow>(string name, Func<TRow, object> keyBy, Func<TRow, string> label, int limit) => new()
        {
            Name = name,
            Limit = limit,
            RowType = typeof(TRow),
            Read = value => value switch
            {
                null => Array.Empty<object>(),
                IEnumerable<TRow> rows => rows.Where(r => r != null).Cast<object>().ToList(),
                JArray array => array.ToObject<List<TRow>>().Cast<object>().ToList(),
                string json when string.IsNullOrWhiteSpace(json) => Array.Empty<object>(),
                string json => JsonConvert.DeserializeObject<List<TRow>>(json).Cast<object>().ToList(),
                _ => throw new NotSupportedException($"{value.GetType().Name} isn't a list of {typeof(TRow).Name}."),
            },
            Key = row =>
            {
                var key = keyBy((TRow)row);
                return AuditFieldWriter.IsSimple(key)
                    ? new Dictionary<string, object> { ["key"] = key }
                    : AuditFieldWriter.Members(key).ToDictionary(m => Naming.Camel(m.Key), m => m.Value, StringComparer.Ordinal);
            },
            Label = label == null ? null : row => label((TRow)row),
        };
    }

    /// <summary>
    /// The fields of one change. Every value that reaches a change passes <see cref="Write"/>, which is what makes a
    /// declared secret impossible to write by another road.
    /// </summary>
    internal sealed class AuditFieldWriter
    {
        static readonly ConcurrentDictionary<Type, PropertyInfo[]> membersOf = new();
        static readonly JsonSerializer serializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver { NamingStrategy = new CamelCaseNamingStrategy(false, false) },
            Converters = { new StringEnumConverter() },
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            NullValueHandling = NullValueHandling.Ignore,
        });

        readonly AuditEntityConfiguration entity;
        readonly AuditModel model;

        public AuditFieldWriter(AuditEntityConfiguration entity, AuditModel model)
        {
            this.entity = entity;
            this.model = model;
        }

        public Dictionary<string, AuditFieldChange> Fields { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Masked { get; } = new(StringComparer.Ordinal);
        public List<AuditChange> Rows { get; } = new();

        /// <summary>Writes what differs between two values of one property. Null to null writes nothing.</summary>
        public void Write(string clrPath, string name, object old, object @new) =>
            Write(clrPath, name, old, @new, entity.DepthOf(clrPath), null);

        void Write(string clrPath, string name, object old, object @new, int depth, Func<string, bool> secretKey)
        {
            // No list and an empty one are the same to whoever reads it.
            if (old is null or ICollection { Count: 0 } && @new is null or ICollection { Count: 0 }) return;
            entity.Rules.TryGetValue(clrPath, out var rule);
            if (rule != null)
            {
                if (rule.Secret)
                {
                    if (!Same(old, @new)) Masked.Add(name);
                    return;
                }
                if (rule.Summary)
                {
                    var (before, after) = (Summarize(old), Summarize(@new));
                    if (before != after) Fields[name] = new AuditFieldChange(before, after);
                    return;
                }
                if (rule.Rows != null)
                {
                    WriteRows(rule.Rows, clrPath, name, old, @new);
                    return;
                }
                secretKey = rule.SecretKey ?? secretKey;
            }

            if (rule?.Depth > 0)
            {
                old = Parsed(old, rule.TextType);
                @new = Parsed(@new, rule.TextType);
            }
            // Dictionaries are written per key whether declared or not; other objects only as deep as declared.
            if (old is IDictionary || @new is IDictionary || depth > 0 && (HasMembers(old) || HasMembers(@new)))
            {
                var before = Members(old);
                var after = Members(@new);
                foreach (var key in before.Keys.Union(after.Keys).OrderBy(k => k, StringComparer.Ordinal))
                {
                    before.TryGetValue(key, out var a);
                    after.TryGetValue(key, out var b);
                    var path = clrPath + "." + key;
                    if (entity.Ignored.Contains(path)) continue;
                    var field = entity.FieldNames.TryGetValue(path, out var pinned) ? pinned : name + "." + (old is IDictionary or JObject || @new is IDictionary or JObject ? key : Naming.Camel(key));
                    if ((secretKey ?? model.SecretKey)?.Invoke(key) == true)
                    {
                        if (!Same(a, b)) Masked.Add(field);
                        continue;
                    }
                    Write(path, field, a, b, depth - 1, secretKey);
                }
                return;
            }

            var whole = entity.DepthOf(clrPath) == 0 && !InsideJson(clrPath); // a value nothing was declared about
            if (whole ? ValuesEqual(old, @new) : Same(old, @new)) return;
            Fields[name] = whole ? new AuditFieldChange(old, @new) : new AuditFieldChange(Leaf(old), Leaf(@new));
        }

        bool InsideJson(string clrPath)
        {
            for (var dot = clrPath.LastIndexOf('.'); dot > 0; dot = clrPath.LastIndexOf('.', dot - 1))
                if (entity.DepthOf(clrPath[..dot]) > 0) return true;
            return false;
        }

        void WriteRows(AuditRowsRule rule, string clrPath, string name, object old, object @new)
        {
            var before = rule.Read(old).Select(r => (Row: r, Key: rule.Key(r))).ToList();
            var after = rule.Read(@new).Select(r => (Row: r, Key: rule.Key(r))).ToList();
            var beforeByKey = Index(before);
            var afterByKey = Index(after);
            if (beforeByKey == null || afterByKey == null)
            {
                var (a, b) = (Leaf(old), Leaf(@new));
                if (!Same(a, b)) Fields[name] = new AuditFieldChange(a, b);
                return;
            }

            var rows = new List<AuditChange>();
            foreach (var (row, key) in before.Where(r => !afterByKey.ContainsKey(AuditCapture.KeyString(r.Key))))
                rows.Add(Row(rule, clrPath, key, row, null));
            foreach (var (row, key) in after)
            {
                beforeByKey.TryGetValue(AuditCapture.KeyString(key), out var previous);
                var change = Row(rule, clrPath, key, previous, row);
                if (previous == null || change.Fields.Count > 0 || change.Masked.Count > 0) rows.Add(change);
            }

            if (rows.Count > rule.Limit)
                Fields[name] = new AuditFieldChange(null, new AuditRowCounts(
                    rows.Count(r => r.Operation == AuditOperation.Added),
                    rows.Count(r => r.Operation == AuditOperation.Modified),
                    rows.Count(r => r.Operation == AuditOperation.Removed)));
            else
                Rows.AddRange(rows);
        }

        static Dictionary<string, object> Index(List<(object Row, IReadOnlyDictionary<string, object> Key)> rows)
        {
            var index = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (row, key) in rows)
                if (!index.TryAdd(AuditCapture.KeyString(key), row))
                    return null;
            return index;
        }

        AuditChange Row(AuditRowsRule rule, string clrPath, IReadOnlyDictionary<string, object> key, object old, object @new)
        {
            var writer = new AuditFieldWriter(entity, model);
            var (before, after) = (Members(old), Members(@new));
            foreach (var member in before.Keys.Union(after.Keys))
            {
                before.TryGetValue(member, out var a);
                after.TryGetValue(member, out var b);
                var path = clrPath + "[]." + member;
                if (entity.Ignored.Contains(path)) continue;
                // A form sends an empty text where the stored row has none: nothing changed.
                if (a is null or "" && b is null or "") continue;
                var name = entity.RowFieldName(path, member);
                if (model.SecretKey?.Invoke(member) == true)
                {
                    if (!Same(a, b)) writer.Masked.Add(name);
                    continue;
                }
                // Two levels cover a row's own small objects; deeper values are written whole.
                writer.Write(path, name, a, b, 2, null);
            }
            return new AuditChange
            {
                Entity = rule.Name,
                RowKey = key,
                Label = rule.Label?.Invoke(@new ?? old),
                Operation = old == null ? AuditOperation.Added : @new == null ? AuditOperation.Removed : AuditOperation.Modified,
                Fields = writer.Fields,
                Masked = writer.Masked.ToList(),
            };
        }

        // ---------------------------------------------------------------- values

        internal static bool IsSimple(object value) => value is null or string or IFormattable or bool or char or byte[] or JValue or Enum;

        static bool HasMembers(object value) =>
            value is IDictionary or JObject || !IsSimple(value) && value is not IEnumerable;

        /// <summary>The members of an object, a dictionary or a JSON object. Null has none.</summary>
        internal static Dictionary<string, object> Members(object value)
        {
            var members = new Dictionary<string, object>(StringComparer.Ordinal);
            switch (value)
            {
                case null:
                    break;
                case JObject json:
                    foreach (var (name, token) in json) members[name] = Unwrap(token);
                    break;
                case IDictionary dictionary:
                    foreach (DictionaryEntry entry in dictionary)
                        members[Convert.ToString(entry.Key, CultureInfo.InvariantCulture)] = Unwrap(entry.Value);
                    break;
                default:
                    if (!HasMembers(value)) break;
                    foreach (var property in Properties(value.GetType())) members[property.Name] = Unwrap(property.GetValue(value));
                    break;
            }
            return members;
        }

        internal static PropertyInfo[] Properties(Type type) => membersOf.GetOrAdd(type, t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0
                            && !p.IsDefined(typeof(JsonIgnoreAttribute), true)
                            && !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true))
                .ToArray());

        static object Unwrap(object value) => value is JValue json ? json.Value : value;

        /// <summary>JSON kept as text is read, so its members can be compared. Other text stays text.</summary>
        static object Parsed(object value, Type type)
        {
            if (value is not string text) return value;
            var trimmed = text.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] is not ('{' or '[')) return value;
            try { return type == null ? JToken.Parse(text) : JsonConvert.DeserializeObject(text, type); }
            catch (JsonException) { return value; }
        }

        /// <summary>A value that isn't written member by member: simple values as they are, anything else as JSON.</summary>
        static object Leaf(object value) => IsSimple(value) || value is JToken ? value : JToken.FromObject(value, serializer);

        static bool Same(object a, object b)
        {
            if (ValuesEqual(a, b)) return true;
            // An empty list and none are the same thing to a reader.
            if (IsSimple(a) && IsSimple(b)) return false;
            if (a == null || b == null) return a is IEnumerable x and not string && !x.Cast<object>().Any() || b is IEnumerable y and not string && !y.Cast<object>().Any();
            return JToken.DeepEquals(AsToken(a), AsToken(b));
        }

        static JToken AsToken(object value) => value as JToken ?? JToken.FromObject(value, serializer);

        static bool ValuesEqual(object a, object b)
        {
            if (Equals(a, b)) return true;
            if (a == null || b == null || a is string || b is string) return false;
            if (a is IEnumerable ea && b is IEnumerable eb)
                return ea.Cast<object>().SequenceEqual(eb.Cast<object>());
            return false;
        }

        static AuditValueSummary Summarize(object value)
        {
            if (value == null) return null;
            var bytes = value as byte[] ?? Encoding.UTF8.GetBytes(value as string ?? AsToken(value).ToString(Formatting.None));
            return new AuditValueSummary(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant());
        }
    }
}
