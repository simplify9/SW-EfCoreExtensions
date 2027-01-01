using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Metadata;

namespace SW.EfCoreExtensions
{
    /// <summary>
    /// Which entities are audited, grouped under which aggregate roots, and how they read. Built once
    /// per DbContext type and kept in a static field:
    /// <code>
    /// static readonly AuditModel Audit = AuditModel.Configure(a =>
    /// {
    ///     a.IgnoreProperties("CreatedOn", "CreatedBy", "ModifiedOn", "ModifiedBy");
    ///     a.SoftDelete("Deleted");
    ///     a.Root&lt;Order&gt;("order", key: o =&gt; o.Number, version: o =&gt; o.ChangeVersion);
    ///     a.Entity&lt;OrderLine&gt;("line").Label(l =&gt; l.Sku).MatchBy(l =&gt; l.Sku);
    /// });
    /// </code>
    /// </summary>
    /// <remarks>
    /// Only the listed entity types are audited. A listed entity that isn't a root is attached to the
    /// roots it reaches by following foreign keys from dependent to principal (the shortest path to
    /// each root), so children and grandchildren need no code of their own. Owned types are folded
    /// into their owner. This is configuration kept outside the EF model on purpose: model annotations
    /// would be written into every migration snapshot.
    /// </remarks>
    public sealed class AuditModel
    {
        readonly ConditionalWeakTable<IModel, ResolvedAuditModel> resolved = new();

        internal List<AuditEntityConfiguration> Entities { get; } = new();
        internal HashSet<string> IgnoredPropertyNames { get; } = new(StringComparer.Ordinal);
        internal string SoftDeleteProperty { get; set; }
        internal Func<string, bool> SecretKey { get; set; }

        /// <summary>The names of the roots, in the order they were declared.</summary>
        public IReadOnlyList<string> Roots => Entities.Where(e => e.Root != null).Select(e => e.Name).ToList();

        /// <summary>The CLR types this model audits, roots included.</summary>
        public IReadOnlyList<Type> AuditedTypes => Entities.Select(e => e.ClrType).ToList();

        /// <summary>The audit name of a root's CLR type; null when the type isn't a root of this model.</summary>
        public string RootName(Type clrType) =>
            Entities.FirstOrDefault(e => e.Root != null && e.ClrType.IsAssignableFrom(clrType))?.Name;

        /// <summary>What an entity is, by its audit name: for finding the records that a history refers to. Null when there is none.</summary>
        public AuditEntityType Find(string name) =>
            Entities.FirstOrDefault(e => e.Name == name || e.NamesWhen.Any(n => n.Name == name)) is { } entity
                ? new AuditEntityType(name, entity.ClrType,
                    entity.Root != null ? entity.Root.KeyProperty : entity.LabelProperties.Count == 1 ? entity.LabelProperties[0] : null,
                    entity.Root?.TitleProperty)
                : null;

        AuditModel() { }

        public static AuditModel Configure(Action<AuditModelBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));
            var model = new AuditModel();
            configure(new AuditModelBuilder(model));
            if (!model.Entities.Any(e => e.Root != null))
                throw new InvalidOperationException("An audit model needs at least one root.");
            return model;
        }

        internal ResolvedAuditModel Resolve(IModel model) =>
            resolved.GetValue(model, m => new ResolvedAuditModel(this, m));

        /// <summary>
        /// Every field the audit can write, per root and entity, with its kind (<c>string</c>,
        /// <c>integer</c>, <c>number?</c>, <c>map&lt;string&gt;</c>...). Commit this listing and diff it on
        /// pull requests: a removed or renamed field changes what history and change events say.
        /// </summary>
        public IReadOnlyList<AuditVocabularyEntry> Describe(IModel model) => AuditVocabulary.Describe(Resolve(model));
    }

    /// <summary>
    /// An entity of an <see cref="AuditModel"/>: its class, and the properties people know it by, when declared: a
    /// root's key and title, or a child's label when that is one property.
    /// </summary>
    public sealed record AuditEntityType(string Name, Type ClrType, string KeyProperty, string TitleProperty);

    /// <summary>One line of <see cref="AuditModel.Describe"/>.</summary>
    public sealed record AuditVocabularyEntry(string Root, string Entity, string Field, string Kind)
    {
        /// <summary>For an amount: the field holding its currency.</summary>
        public string Currency { get; init; }

        /// <summary>For a field that points at another record: what kind of record.</summary>
        public string Reference { get; init; }

        /// <summary>Left out of a history shown outside the company.</summary>
        public bool StaffOnly { get; init; }

        /// <summary>Computed by the application from other fields, not entered.</summary>
        public bool Derived { get; init; }

        /// <summary>The entity's label is this field alone: a label that <see cref="Reference"/> can say more about. Not in the listing.</summary>
        public bool IsLabel { get; init; }

        /// <summary>Tab-separated; what was declared beyond the kind comes last, only when there is any.</summary>
        public override string ToString()
        {
            var more = string.Join(" ", new[]
            {
                Currency == null ? null : "currency=" + Currency,
                Reference == null ? null : "reference=" + Reference,
                StaffOnly ? "staffOnly" : null,
                Derived ? "derived" : null,
            }.Where(p => p != null));
            return $"{Root}\t{Entity}\t{Field}\t{Kind}" + (more == "" ? "" : "\t" + more);
        }
    }

    public sealed class AuditModelBuilder
    {
        readonly AuditModel model;

        internal AuditModelBuilder(AuditModel model) => this.model = model;

        /// <summary>
        /// An aggregate root. <paramref name="key"/> is a business key written beside the primary key
        /// (a uid, a number). <paramref name="version"/> is a numeric column that
        /// <see cref="AuditCapture.BumpVersionsAsync"/> increases by one per change set.
        /// <paramref name="title"/> is what people call the record: written as it was at the time, because a
        /// list of ids can't be read.
        /// </summary>
        public AuditEntityBuilder<T> Root<T>(string name, Expression<Func<T, object>> key = null,
            Expression<Func<T, object>> version = null, Expression<Func<T, object>> title = null) where T : class
        {
            var entity = Add(typeof(T), name);
            entity.Root = new AuditRootConfiguration(entity)
            {
                KeyProperty = key == null ? null : MemberNames.Single(key),
                VersionProperty = version == null ? null : MemberNames.Single(version),
                TitleProperty = title == null ? null : MemberNames.Single(title),
            };
            return new AuditEntityBuilder<T>(entity);
        }

        /// <summary>An audited entity under one or more roots. <paramref name="name"/> defaults to the camelCased type name.</summary>
        public AuditEntityBuilder<T> Entity<T>(string name = null) where T : class =>
            new(Add(typeof(T), name));

        /// <summary>Properties left out of every entity, by CLR name (audit columns, typically).</summary>
        public AuditModelBuilder IgnoreProperties(params string[] names)
        {
            foreach (var name in names) model.IgnoredPropertyNames.Add(name);
            return this;
        }

        /// <summary>
        /// A boolean property that marks a row as deleted. A change from false to true reads as
        /// <see cref="AuditOperation.Removed"/>.
        /// </summary>
        public AuditModelBuilder SoftDelete(string flagProperty)
        {
            model.SoftDeleteProperty = flagProperty;
            return this;
        }

        /// <summary>
        /// Which keys hold secrets, for every dictionary and JSON value of the model: such a value is never written,
        /// only that it changed. Columns are declared one by one with
        /// <see cref="AuditEntityBuilder{T}.Secret(Expression{Func{T, object}})"/>.
        /// </summary>
        public AuditModelBuilder SecretKeys(Func<string, bool> isSecret)
        {
            model.SecretKey = isSecret;
            return this;
        }

        AuditEntityConfiguration Add(Type type, string name)
        {
            if (model.Entities.Any(e => e.ClrType == type))
                throw new InvalidOperationException($"{type.Name} is configured twice in the audit model.");
            var entity = new AuditEntityConfiguration(type, name ?? Naming.Camel(type.Name), model.Entities.Count);
            model.Entities.Add(entity);
            return entity;
        }
    }

    public sealed class AuditEntityBuilder<T> where T : class
    {
        readonly AuditEntityConfiguration entity;

        internal AuditEntityBuilder(AuditEntityConfiguration entity) => this.entity = entity;

        /// <summary>
        /// For a class owned in several lists: what its rows are called in the list at <paramref name="path"/>, the
        /// navigations that lead there from the class that isn't owned (<c>"Billing.Contacts"</c>).
        /// </summary>
        public AuditEntityBuilder<T> NamedIn(string path, string name)
        {
            entity.Places[path] = name;
            return this;
        }

        /// <summary>
        /// For a class that holds two things: what a row is called when <paramref name="when"/> holds (a fee that is a cost), so
        /// that a history can tell them apart, or leave one out for some readers.
        /// </summary>
        public AuditEntityBuilder<T> NamedWhen(Func<T, bool> when, string name)
        {
            if (entity.Root != null) throw new InvalidOperationException($"{typeof(T).Name} is a root: its history is found by one name.");
            entity.NamesWhen.Add((e => when((T)e), name));
            return this;
        }

        /// <summary>
        /// Rows of this class that are never written: what the application keeps for itself among what people enter (a
        /// session's id among an order's references). Not for roots.
        /// </summary>
        public AuditEntityBuilder<T> Except(Func<T, bool> rows)
        {
            if (entity.Root != null) throw new InvalidOperationException($"{typeof(T).Name} is a root: use {nameof(UnrecordedWhile)}.");
            entity.Excepted = e => rows((T)e);
            return this;
        }

        /// <summary>
        /// The properties whose values name a row on screen, joined by " / ". Also one of what the row owns or, when it is
        /// loaded, points at: <c>x => x.Lot.ProductId</c>.
        /// </summary>
        public AuditEntityBuilder<T> Label(Expression<Func<T, object>> properties)
        {
            entity.LabelProperties = MemberNames.Of(properties);
            return this;
        }

        /// <summary>
        /// The properties that identify a row when the application replaces rows instead of updating
        /// them. In one change set, a removed and an added row with the same values here are folded
        /// into one modification listing only the fields that differ. Use <c>x =&gt; new { x.A, x.B }</c>
        /// for several, and values of what the row owns or points at like in <see cref="Label"/>.
        /// </summary>
        public AuditEntityBuilder<T> MatchBy(Expression<Func<T, object>> properties)
        {
            entity.MatchProperties = MemberNames.Of(properties);
            return this;
        }

        /// <summary>Leaves properties out. Owned members by dotted CLR path: <c>"Consignee.Notes"</c>.</summary>
        public AuditEntityBuilder<T> Ignore(params string[] properties)
        {
            foreach (var property in properties) entity.Ignored.Add(property);
            return this;
        }

        public AuditEntityBuilder<T> Ignore(Expression<Func<T, object>> properties)
        {
            foreach (var property in MemberNames.Of(properties)) entity.Ignored.Add(property);
            return this;
        }

        /// <summary>
        /// Pins a property's (or owned navigation's) audit name, so a C# rename doesn't change what
        /// history says. Members of owned and JSON values by dotted CLR path: <c>"Consignee.City"</c>, and theirs follow.
        /// Fields of a JSON list's rows: <c>"Prices[].ZIP"</c>.
        /// </summary>
        public AuditEntityBuilder<T> FieldName(string property, string auditName)
        {
            entity.FieldNames[property] = auditName;
            return this;
        }

        public AuditEntityBuilder<T> FieldName(Expression<Func<T, object>> property, string auditName) =>
            FieldName(MemberNames.Single(property), auditName);

        /// <summary>
        /// Only in the history of <typeparamref name="TRoot"/>; call it once per root. Without it, an entity is in the history
        /// of every root its foreign keys lead to, and one of those may have far too many (all lines of one product). The
        /// key to a root left out is a field like any other. Not for roots.
        /// </summary>
        public AuditEntityBuilder<T> Within<TRoot>() where TRoot : class
        {
            if (entity.Root != null) throw new InvalidOperationException($"{typeof(T).Name} is a root: its changes are in its own history.");
            entity.Within.Add(typeof(TRoot));
            return this;
        }

        /// <summary>
        /// Something <typeparamref name="TRoot"/> holds for a while, with a history of its own elsewhere (a fee on an invoice):
        /// in the history of <typeparamref name="TRoot"/> only when it joins or leaves, not when its own values change. More
        /// than <paramref name="limit"/> rows in one save are written as counts (<see cref="AuditRowCounts"/>), in a field
        /// named after the entity: <c>feeCount</c>.
        /// </summary>
        public AuditEntityBuilder<T> MemberOf<TRoot>(int limit = 200) where TRoot : class
        {
            entity.MemberOf[typeof(TRoot)] = limit;
            return this;
        }

        /// <summary>
        /// In the history of <typeparamref name="TRoot"/> only while the row belongs to no other root: a fee is in its order's
        /// history, and in its customer's when it has no order. A root it is only a member of
        /// (<see cref="MemberOf{TRoot}"/>) doesn't count.
        /// </summary>
        public AuditEntityBuilder<T> Otherwise<TRoot>() where TRoot : class
        {
            entity.Otherwise.Add(typeof(TRoot));
            return this;
        }

        /// <summary>
        /// Values of a record the row points at, written with it when it is added or removed: a payment line with the
        /// payment's reference, <c>x =&gt; new { x.Payment.Reference, x.Payment.PaidOn }</c>. For a record without a history of
        /// its own. It is only read when it is loaded, or new in the same save.
        /// </summary>
        public AuditEntityBuilder<T> With(Expression<Func<T, object>> values)
        {
            entity.With.AddRange(MemberNames.Of(values));
            return this;
        }

        /// <summary>
        /// Values that identify whom the record belongs to, for deciding who may read its history. The names are the
        /// ones given here: <c>x =&gt; new { CompanyId = x.OwnerId }</c>. Roots only.
        /// </summary>
        public AuditEntityBuilder<T> Scope(Expression<Func<T, object>> properties)
        {
            OnRoot(nameof(Scope)).Scope = MemberNames.Named(properties);
            return this;
        }

        /// <summary>
        /// Another record the changes of this root should also be found from, named by its key. A list gives one link per
        /// value; a key that changes gives the old and the new. Roots only.
        /// </summary>
        public AuditEntityBuilder<T> Link(string type, Expression<Func<T, object>> key)
        {
            OnRoot(nameof(Link)).Links.Add((type, MemberNames.Single(key)));
            return this;
        }

        /// <summary>
        /// The changes of this root should also be found from the <typeparamref name="TRoot"/> it belongs to, however many
        /// foreign keys away (a shelf from its warehouse): a link with that root's name and primary key. Roots only.
        /// </summary>
        public AuditEntityBuilder<T> Link<TRoot>() where TRoot : class
        {
            OnRoot(nameof(Link)).LinkedRoots.Add(typeof(TRoot));
            return this;
        }

        /// <summary>
        /// The root is created by an import, with many children: its creation says how many of each, and children are
        /// written one by one only when they change later. Roots only.
        /// </summary>
        public AuditEntityBuilder<T> CreatedByImport()
        {
            OnRoot(nameof(CreatedByImport)).CreatedByImport = true;
            return this;
        }

        /// <summary>
        /// Nothing is written of a root while this holds, its removal included: for a record that is thrown away with its
        /// data unless something confirms it (a sign-up whose email nobody verified). Its history starts with the save
        /// after which it no longer holds. Roots only; it is asked of a root that is loaded.
        /// </summary>
        public AuditEntityBuilder<T> UnrecordedWhile(Func<T, bool> holds)
        {
            OnRoot(nameof(UnrecordedWhile)).Unrecorded = e => holds((T)e);
            return this;
        }

        /// <summary>Never written, old or new: the change only names the field (<see cref="AuditChange.Masked"/>).</summary>
        public AuditEntityBuilder<T> Secret(Expression<Func<T, object>> properties)
        {
            foreach (var property in MemberNames.Of(properties)) entity.Rule(property).Secret = true;
            return this;
        }

        /// <summary>Members of owned or JSON values, by dotted CLR path.</summary>
        public AuditEntityBuilder<T> Secret(params string[] paths)
        {
            foreach (var path in paths) entity.Rule(path).Secret = true;
            return this;
        }

        /// <summary>
        /// The keys of one dictionary (or JSON value) that hold secrets, instead of the model's rule: <c>_ => false</c>
        /// for one whose keys are codes, not names, and only look like it.
        /// </summary>
        public AuditEntityBuilder<T> SecretKeys(Expression<Func<T, object>> dictionary, Func<string, bool> isSecret)
        {
            entity.Rule(MemberNames.Single(dictionary)).SecretKey = isSecret;
            return this;
        }

        /// <summary>
        /// A large value, written as its size and hash (<see cref="AuditValueSummary"/>): enough to see that it changed.
        /// </summary>
        public AuditEntityBuilder<T> Summarize(Expression<Func<T, object>> properties)
        {
            foreach (var property in MemberNames.Of(properties)) entity.Rule(property).Summary = true;
            return this;
        }

        /// <summary>
        /// An object stored in one column (JSON through a converter, or JSON text): written member by member under dotted
        /// names, to <paramref name="depth"/> levels, instead of as a whole.
        /// </summary>
        public AuditEntityBuilder<T> Json(Expression<Func<T, object>> property, int depth = 6)
        {
            entity.Rule(MemberNames.Single(property)).Depth = depth;
            return this;
        }

        /// <summary>
        /// A list of objects in one column, compared row by row: every added, changed or removed row is a change of its
        /// own under <paramref name="name"/>. The list may sit inside a JSON value. Rows whose key isn't unique are
        /// written as whole lists, and more than <paramref name="limit"/> changed rows as counts
        /// (<see cref="AuditRowCounts"/>).
        /// </summary>
        public AuditEntityBuilder<T> Json<TRow>(Expression<Func<T, IEnumerable<TRow>>> rows, string name,
            Func<TRow, object> keyBy, Func<TRow, string> label = null, int limit = 2000)
        {
            entity.Rule(MemberNames.Single(rows)).Rows = AuditRowsRule.For(name, keyBy, label, limit);
            return this;
        }

        /// <summary>JSON kept as text, whose shape is <typeparamref name="TValue"/>: its members are listed, and can be declared, like any object's.</summary>
        public AuditEntityBuilder<T> Json<TValue>(Expression<Func<T, string>> text, int depth = 6) where TValue : class
        {
            var rule = entity.Rule(MemberNames.Single(text));
            rule.Depth = depth;
            rule.TextType = typeof(TValue);
            return this;
        }

        /// <summary>A list of objects kept as JSON text, compared row by row.</summary>
        public AuditEntityBuilder<T> Json<TRow>(Expression<Func<T, string>> text, string name, Func<TRow, object> keyBy,
            Func<TRow, string> label = null, int limit = 2000)
        {
            entity.Rule(MemberNames.Single(text)).Rows = AuditRowsRule.For(name, keyBy, label, limit);
            return this;
        }

        /// <summary>
        /// What an empty <paramref name="property"/> stands for, like a draft that is empty while nothing differs from what
        /// is published: a change from or to empty is written as one from or to that. <paramref name="value"/> reads it from
        /// the entity, where the application puts it before saving; null when it didn't.
        /// </summary>
        public AuditEntityBuilder<T> WhenNone(Expression<Func<T, object>> property, Func<T, object> value)
        {
            entity.Rule(MemberNames.Single(property)).WhenNone = e => value((T)e);
            return this;
        }

        /// <summary>Pairs an amount with the field that holds its currency.</summary>
        public AuditEntityBuilder<T> Money(Expression<Func<T, object>> amount, Expression<Func<T, object>> currency) =>
            Money(MemberNames.Single(amount), MemberNames.Single(currency));

        public AuditEntityBuilder<T> Money(string amountPath, string currencyPath)
        {
            entity.Rule(amountPath).CurrencyPath = currencyPath;
            return this;
        }

        /// <summary>The field names another record; <paramref name="target"/> says what kind.</summary>
        public AuditEntityBuilder<T> Reference(Expression<Func<T, object>> property, string target) =>
            Reference(MemberNames.Single(property), target);

        public AuditEntityBuilder<T> Reference(string path, string target)
        {
            entity.Rule(path).Reference = target;
            return this;
        }

        /// <summary>Fields a history shown outside the company must leave out.</summary>
        public AuditEntityBuilder<T> StaffOnly(params string[] paths)
        {
            foreach (var path in paths) entity.Rule(path).StaffOnly = true;
            return this;
        }

        public AuditEntityBuilder<T> StaffOnly(Expression<Func<T, object>> properties) =>
            StaffOnly(MemberNames.Of(properties).ToArray());

        /// <summary>Fields the application computes from others (totals, flags), so a history can set them apart.</summary>
        public AuditEntityBuilder<T> Derived(params string[] paths)
        {
            foreach (var path in paths) entity.Rule(path).Derived = true;
            return this;
        }

        public AuditEntityBuilder<T> Derived(Expression<Func<T, object>> properties) =>
            Derived(MemberNames.Of(properties).ToArray());

        /// <summary>
        /// Says what a value is where its type doesn't: <c>"date"</c> for a day kept in a <see cref="DateTime"/>,
        /// <c>"localdatetime"</c> for a time as somebody's clock showed it, which must not be converted.
        /// </summary>
        public AuditEntityBuilder<T> Kind(string kind, Expression<Func<T, object>> properties) =>
            Kind(kind, MemberNames.Of(properties).ToArray());

        /// <summary>For values inside others, by their paths: <c>"Options.ValidFrom"</c>, <c>"Prices[].ValidFrom"</c>.</summary>
        public AuditEntityBuilder<T> Kind(string kind, params string[] paths)
        {
            foreach (var path in paths) entity.Rule(path).Kind = kind;
            return this;
        }

        AuditRootConfiguration OnRoot(string method) =>
            entity.Root ?? throw new InvalidOperationException($"{method} is for roots; {typeof(T).Name} is not one.");
    }

    internal sealed class AuditEntityConfiguration
    {
        public AuditEntityConfiguration(Type clrType, string name, int order)
        {
            ClrType = clrType;
            Name = name;
            Order = order;
        }

        public Type ClrType { get; }
        public string Name { get; }
        public int Order { get; }
        public AuditRootConfiguration Root { get; set; }
        public IReadOnlyList<string> LabelProperties { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> MatchProperties { get; set; }
        public List<(Func<object, bool> When, string Name)> NamesWhen { get; } = new();
        public Func<object, bool> Excepted { get; set; }
        /// <summary>For an owned class: its name by the navigations that lead to it.</summary>
        public Dictionary<string, string> Places { get; } = new(StringComparer.Ordinal);
        /// <summary>The roots whose history it is in; empty for all.</summary>
        public HashSet<Type> Within { get; } = new();
        /// <summary>The roots that only see it join and leave, with how many rows of one save are written one by one.</summary>
        public Dictionary<Type, int> MemberOf { get; } = new();
        /// <summary>The roots that have it only while no other root does.</summary>
        public HashSet<Type> Otherwise { get; } = new();
        /// <summary>Values of records it points at: a navigation and a property each.</summary>
        public List<string> With { get; } = new();
        public HashSet<string> Ignored { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> FieldNames { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, AuditFieldRule> Rules { get; } = new(StringComparer.Ordinal);

        /// <summary>The rule of a CLR path, made on first use while configuring.</summary>
        public AuditFieldRule Rule(string clrPath) =>
            Rules.TryGetValue(clrPath, out var rule) ? rule : Rules[clrPath] = new AuditFieldRule();

        /// <summary>How many levels of an object's members are fields of their own; 0 for a value written whole.</summary>
        public int DepthOf(string clrPath) =>
            Rules.TryGetValue(clrPath, out var rule) && rule.Depth is { } depth ? depth
            : Rules.Keys.Any(p => p.StartsWith(clrPath + ".", StringComparison.Ordinal)) ? 6
            : 0;

        /// <summary>A field of a JSON list's row, which is an entity of its own: the member alone, without the list's name.</summary>
        public string RowFieldName(string clrPath, string member) =>
            FieldNames.TryGetValue(clrPath, out var pinned) ? pinned : Naming.Camel(member);

        public string FieldName(string clrPath)
        {
            if (FieldNames.TryGetValue(clrPath, out var pinned)) return pinned;
            var dot = clrPath.LastIndexOf('.');
            return dot < 0
                ? Naming.Camel(clrPath)
                : FieldName(clrPath[..dot]) + "." + Naming.Camel(clrPath[(dot + 1)..]);
        }
    }

    internal sealed class AuditRootConfiguration
    {
        public AuditRootConfiguration(AuditEntityConfiguration entity) => Entity = entity;

        public AuditEntityConfiguration Entity { get; }
        public string Name => Entity.Name;
        public string KeyProperty { get; init; }
        public string VersionProperty { get; init; }
        public string TitleProperty { get; init; }
        public IReadOnlyList<(string Name, string Property)> Scope { get; set; } = Array.Empty<(string, string)>();
        public List<(string Type, string Property)> Links { get; } = new();
        /// <summary>The roots it belongs to by foreign keys.</summary>
        public List<Type> LinkedRoots { get; } = new();
        public bool CreatedByImport { get; set; }
        public Func<object, bool> Unrecorded { get; set; }

        /// <summary>What a change set says about its root beside the primary key.</summary>
        public IEnumerable<string> DescribingProperties =>
            new[] { KeyProperty, TitleProperty }.Where(p => p != null)
                .Concat(Scope.Select(s => s.Property)).Concat(Links.Select(l => l.Property)).Distinct();
    }

    /// <summary>How one field is written. Which of these a field has is declared; none is guessed.</summary>
    internal sealed class AuditFieldRule
    {
        public bool Secret { get; set; }
        public Func<string, bool> SecretKey { get; set; }
        public bool Summary { get; set; }
        public int? Depth { get; set; }
        /// <summary>For JSON kept as text: the class it is written from.</summary>
        public Type TextType { get; set; }
        public AuditRowsRule Rows { get; set; }
        public Func<object, object> WhenNone { get; set; }
        public string CurrencyPath { get; set; }
        public string Reference { get; set; }
        public string Kind { get; set; }
        public bool StaffOnly { get; set; }
        public bool Derived { get; set; }
    }

    /// <summary>A way from an audited entity to one of its roots: the foreign keys to follow, in order.</summary>
    internal sealed record AuditRootPath(AuditRootConfiguration Root, IEntityType RootType, IReadOnlyList<IForeignKey> ForeignKeys);

    internal sealed class ResolvedEntity
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<IProperty, bool> audited = new();

        public AuditEntityConfiguration Configuration { get; init; }
        public IEntityType EntityType { get; init; }
        public IReadOnlyList<AuditRootPath> Paths { get; init; }
        /// <summary>For a root: the ways to the roots it is linked to, with their names.</summary>
        public IReadOnlyList<(string Type, AuditRootPath Path)> LinkPaths { get; init; } = Array.Empty<(string, AuditRootPath)>();

        public bool IsMember(AuditRootPath path) => Configuration.MemberOf.ContainsKey(path.Root.Entity.ClrType);
        public bool IsOtherwise(AuditRootPath path) => Configuration.Otherwise.Contains(path.Root.Entity.ClrType);

        /// <summary>Its audit name: the entity's, or the one given to the place that owns it.</summary>
        public string Name => name ??= Configuration.Places.GetValueOrDefault(Place(EntityType) ?? "", Configuration.Name);
        string name;

        /// <summary>What one row of it is called.</summary>
        public string NameOf(object row) => Configuration.NamesWhen.FirstOrDefault(n => n.When(row)).Name ?? Name;
        public IEnumerable<string> Names => Configuration.NamesWhen.Select(n => n.Name).Prepend(Name);

        /// <summary>The navigations from the class that isn't owned to this one; null for one that isn't owned either.</summary>
        internal static string Place(IEntityType type)
        {
            string place = null;
            for (var ownership = type.FindOwnership(); ownership != null; ownership = ownership.PrincipalEntityType.FindOwnership())
                place = ownership.PrincipalToDependent?.Name + (place == null ? null : "." + place);
            return place;
        }

        /// <summary>
        /// Whether a property is written as a field. Never: keys, the foreign key that leads to the only root
        /// (it says where the row belongs, which the change set already says), shadow foreign keys nothing is declared about,
        /// discriminators, store-generated concurrency tokens, the root's version, ignored properties.
        /// </summary>
        public bool IsAudited(IProperty property, AuditModel configuration) =>
            audited.GetOrAdd(property, p =>
                !(!SaysWhoOwns(p) && (p.IsPrimaryKey() || p.IsShadowProperty() && p.IsForeignKey() && !Configuration.Rules.ContainsKey(p.Name))
                  || Paths.All(path => path.ForeignKeys.Count > 0 && path.ForeignKeys[0].Properties.Contains(p))
                  || ((IEntityType)p.DeclaringType).FindDiscriminatorProperty() == p
                  || p.IsConcurrencyToken && p.ValueGenerated == ValueGenerated.OnAddOrUpdate
                  || Configuration.Root?.VersionProperty == p.Name
                  || configuration.IgnoredPropertyNames.Contains(p.Name)
                  || Configuration.Ignored.Contains(p.Name)));

        /// <summary>
        /// A part of the primary key that names one of several roots: the owner's key in an owned list's row, both keys of a row
        /// that joins two. The other root's history has to say which it is.
        /// </summary>
        bool SaysWhoOwns(IProperty property) =>
            EntityType.FindOwnership() is { IsUnique: false } ownership && ownership.Properties.Contains(property)
            || Paths.Count > 1 && Paths.Any(path => path.ForeignKeys.Count > 0 && path.ForeignKeys[0].Properties.Contains(property));

        /// <summary>The fields that only say which root a row belongs to: left out of that root's change sets, and kept in the others'.</summary>
        public IEnumerable<string> FieldsLeadingTo(AuditRootPath path) =>
            path.ForeignKeys.Count == 0 ? Array.Empty<string>() : path.ForeignKeys[0].Properties.Select(p => Configuration.FieldName(p.Name));
    }

    internal sealed class ResolvedAuditModel
    {
        readonly Dictionary<IEntityType, ResolvedEntity> byEntityType = new();

        public AuditModel Configuration { get; }
        public IModel Model { get; }
        public IReadOnlyCollection<ResolvedEntity> Entities => byEntityType.Values;

        public ResolvedAuditModel(AuditModel configuration, IModel model)
        {
            Configuration = configuration;
            Model = model;

            var roots = new Dictionary<IEntityType, AuditRootConfiguration>();
            foreach (var entity in configuration.Entities.Where(e => e.Root != null))
            {
                var type = Find(entity.ClrType);
                roots[type] = entity.Root;
                Validate(type, entity.Root);
            }

            foreach (var entity in configuration.Entities)
            {
                if (entity.Root != null)
                {
                    var type = Find(entity.ClrType);
                    var links = entity.Root.LinkedRoots.Count == 0 ? null : FindPaths(type, roots);
                    byEntityType[type] = new ResolvedEntity
                    {
                        Configuration = entity, EntityType = type,
                        Paths = new[] { new AuditRootPath(entity.Root, type, Array.Empty<IForeignKey>()) },
                        LinkPaths = entity.Root.LinkedRoots.Select(to => links.FirstOrDefault(p => p.Root.Entity.ClrType == to) is { } path
                            ? (path.Root.Name, path)
                            : throw new InvalidOperationException($"No foreign key leads from {entity.ClrType.Name} to {to.Name}.")).ToList(),
                    };
                    Values(entity.LabelProperties.Where(p => p.Contains('.')), type);
                    continue;
                }

                // An owned class is an entity type of its own in every place that owns it; the audited ones are those under a root.
                var types = Model.FindEntityTypes(entity.ClrType).ToList();
                if (types.Count == 0) Find(entity.ClrType);
                foreach (var type in types)
                    if (FindPaths(type, roots).Where(p => entity.Within.Count == 0 || entity.Within.Contains(p.Root.Entity.ClrType)).ToList() is { Count: > 0 } paths)
                        Add(type, paths);
                if (entity.Places.Keys.FirstOrDefault(p => types.All(t => ResolvedEntity.Place(t) != p)) is { } nowhere)
                    throw new InvalidOperationException($"Nothing owns {entity.ClrType.Name} at {nowhere}.");
                if (!types.Any(byEntityType.ContainsKey))
                    throw new InvalidOperationException(
                        $"{entity.ClrType.Name} is audited but no foreign key leads from it to a root " +
                        $"({string.Join(", ", entity.Within.Count > 0 ? entity.Within.Select(t => t.Name) : roots.Keys.Select(r => r.ClrType.Name))}).");

                void Add(IEntityType type, IReadOnlyList<AuditRootPath> paths) =>
                    byEntityType[type] = new ResolvedEntity { Configuration = entity, EntityType = type, Paths = paths };
                if (entity.MemberOf.Keys.Concat(entity.Otherwise).FirstOrDefault(root => types.All(t => byEntityType.GetValueOrDefault(t)?.Paths.Any(p => p.Root.Entity.ClrType == root) != true)) is { } far)
                    throw new InvalidOperationException($"No foreign key leads from {entity.ClrType.Name} to {far.Name}.");
                if (entity.With.FirstOrDefault(p => p.Count(c => c == '.') != 1) is { } deep)
                    throw new InvalidOperationException($"{entity.ClrType.Name}.{deep} is not a value of a record it points at.");
                Values(entity.With.Concat(entity.LabelProperties.Concat(entity.MatchProperties ?? Array.Empty<string>()).Where(p => p.Contains('.'))), types.ToArray());

                void Values(IEnumerable<string> paths, params IEntityType[] of)
                {
                    foreach (var value in paths)
                        if (of.Any(t => value.Split('.')[..^1].Aggregate(t, (at, name) => at?.FindNavigation(name) is { IsCollection: false } to ? to.TargetEntityType : null)
                                ?.FindProperty(value.Split('.')[^1]) == null))
                            throw new InvalidOperationException($"{entity.ClrType.Name}.{value} is not a value of a record it points at.");
                }
            }
        }

        /// <summary>The audited configuration for an entity type, or for its nearest audited base type.</summary>
        public ResolvedEntity Find(IEntityType type)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (byEntityType.TryGetValue(t, out var entity))
                    return entity;
            return null;
        }

        IEntityType Find(Type clrType) =>
            Model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"{clrType.Name} is in the audit model but not in the EF model.");

        static void Validate(IEntityType type, AuditRootConfiguration root)
        {
            foreach (var property in root.DescribingProperties)
                if (type.FindProperty(property) == null)
                    throw new InvalidOperationException($"{type.ClrType.Name} has no property {property}.");
            if (root.VersionProperty != null)
            {
                var version = type.FindProperty(root.VersionProperty)
                    ?? throw new InvalidOperationException($"{type.ClrType.Name} has no property {root.VersionProperty}.");
                var clr = Nullable.GetUnderlyingType(version.ClrType) ?? version.ClrType;
                if (clr != typeof(long) && clr != typeof(int))
                    throw new InvalidOperationException($"The version {type.ClrType.Name}.{root.VersionProperty} must be an int or a long.");
                if (type.FindPrimaryKey()?.Properties.Count != 1)
                    throw new InvalidOperationException($"A versioned root needs a single-column primary key ({type.ClrType.Name}).");
            }
        }

        /// <summary>Shortest foreign-key path from <paramref name="start"/> to each root, dependent to principal.</summary>
        static IReadOnlyList<AuditRootPath> FindPaths(IEntityType start, Dictionary<IEntityType, AuditRootConfiguration> roots)
        {
            var found = new List<AuditRootPath>();
            var seen = new HashSet<IEntityType> { start };
            var frontier = new List<(IEntityType Type, List<IForeignKey> Path)> { (start, new List<IForeignKey>()) };

            while (frontier.Count > 0)
            {
                var next = new List<(IEntityType, List<IForeignKey>)>();
                foreach (var (type, path) in frontier)
                    foreach (var fk in type.GetForeignKeys())
                    {
                        var principal = fk.PrincipalEntityType;
                        var extended = new List<IForeignKey>(path) { fk };
                        var root = RootOf(principal, roots);
                        if (root != null)
                        {
                            if (found.All(p => p.Root != root.Value.Config))
                                found.Add(new AuditRootPath(root.Value.Config, root.Value.Type, extended));
                            continue;
                        }
                        if (seen.Add(principal))
                            next.Add((principal, extended));
                    }
                frontier = next;
            }
            return found;
        }

        static (AuditRootConfiguration Config, IEntityType Type)? RootOf(IEntityType type, Dictionary<IEntityType, AuditRootConfiguration> roots)
        {
            foreach (var candidate in roots)
                if (candidate.Key.IsAssignableFrom(type))
                    return (candidate.Value, candidate.Key);
            return null;
        }
    }

    internal static class Naming
    {
        public static string Camel(string name) =>
            string.IsNullOrEmpty(name) || char.IsLower(name[0]) ? name : char.ToLowerInvariant(name[0]) + name[1..];
    }

    internal static class MemberNames
    {
        public static string Single(LambdaExpression expression)
        {
            var names = Of(expression);
            if (names.Count != 1)
                throw new ArgumentException($"Expected one property, got: {expression}.");
            return names[0];
        }

        public static IReadOnlyList<string> Of(LambdaExpression expression)
        {
            var body = expression.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : expression.Body;
            return body switch
            {
                MemberExpression member => new[] { Path(member) },
                NewExpression created => created.Arguments.Select(a => (a is UnaryExpression { NodeType: ExpressionType.Convert } c ? c.Operand : a) is MemberExpression m
                    ? Path(m)
                    : throw new ArgumentException($"Expected properties, got: {expression}.")).ToArray(),
                _ => throw new ArgumentException($"Expected a property or new {{ ... }} of properties, got: {expression}."),
            };
        }

        /// <summary>The properties with the names an anonymous type gives them, camelCased.</summary>
        public static IReadOnlyList<(string Name, string Property)> Named(LambdaExpression expression)
        {
            var properties = Of(expression);
            return expression.Body is NewExpression { Members: { } members }
                ? properties.Select((p, i) => (Naming.Camel(members[i].Name), p)).ToList()
                : properties.Select(p => (Naming.Camel(p), p)).ToList();
        }

        static string Path(MemberExpression member)
        {
            var parts = new List<string>();
            for (Expression e = member; e is MemberExpression m; e = m.Expression)
                parts.Insert(0, m.Member.Name);
            return string.Join(".", parts);
        }
    }
}
