using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using SW.PrimitiveTypes;

namespace SW.EfCoreExtensions
{
    public static class AuditCaptureExtensions
    {
        /// <summary>
        /// Captures what the pending changes do to each aggregate root of <paramref name="model"/>.
        /// Call it right before <c>SaveChanges</c>, after anything that still edits entities (audit
        /// columns, soft deletion). It only reads, except for one query per entity type when an
        /// audited entity's parent isn't loaded and its root can't be told from its foreign keys.
        /// </summary>
        public static Task<AuditCapture> CaptureChangeSetsAsync(this ChangeTracker changeTracker, AuditModel model,
            CancellationToken cancellationToken = default) =>
            AuditCapture.CaptureAsync(changeTracker, model, cancellationToken);

        /// <summary>
        /// Change sets for writes the tracker never sees (<c>ExecuteUpdate</c>, raw SQL, a bulk import), one per root:
        /// what <paramref name="changes"/> returns for its id. The keys, titles, scope and links are read from the
        /// database, and <see cref="AuditCapture.BumpVersionsAsync"/> works as for a captured save. Call it in the
        /// transaction that makes the change. Values of fields declared secret are dropped, and named in
        /// <see cref="AuditChange.Masked"/> instead.
        /// </summary>
        public static Task<AuditCapture> RecordChangeSetsAsync<TRoot>(this DbContext context, AuditModel model,
            IEnumerable<object> rootIds, Func<object, IReadOnlyList<AuditChange>> changes,
            CancellationToken cancellationToken = default) where TRoot : class =>
            AuditCapture.RecordAsync(context, model, typeof(TRoot), rootIds, changes, cancellationToken);
    }

    /// <summary>
    /// The change sets of one <c>SaveChanges</c>, grouped by aggregate root. See
    /// <see cref="AuditCaptureExtensions.CaptureChangeSetsAsync"/>.
    /// </summary>
    /// <remarks>
    /// Keys that the database generates (identity columns) are only known after the save. With
    /// HiLo, sequences or client-generated keys, <see cref="Complete"/> works before the save, so the
    /// change sets can be written in the same transaction as the data.
    /// </remarks>
    public sealed class AuditCapture
    {
        const int ChunkSize = 1000;

        readonly DbContext context;
        readonly ResolvedAuditModel model;
        readonly List<AuditChangeSet> changeSets = new();
        readonly List<(AuditChange Change, string Field, EntityEntry Entry, string Property)> temporaryFields = new();
        readonly List<AuditChangeSet> describedByTemporary = new();
        readonly List<(AuditChangeSet Set, string Type, RootTarget To)> linked = new();
        TrackedIndex index;

        AuditCapture(DbContext context, ResolvedAuditModel model)
        {
            this.context = context;
            this.model = model;
        }

        /// <summary>The change sets, one per changed root. Keys may still be temporary; see <see cref="Complete"/>.</summary>
        public IReadOnlyList<AuditChangeSet> ChangeSets => changeSets;

        /// <summary>True when no key or field still holds a temporary value, so <see cref="Complete"/> can run now.</summary>
        public bool KeysAreFinal =>
            changeSets.All(s => s.RootEntry == null || !HasTemporaryKey(s.RootEntry))
            && changeSets.SelectMany(s => s.Changes).All(c => !HasTemporaryKey(c.Entry) && !(c.LabelIsTemporary && LabelIsTemporary(c.Entry)))
            && temporaryFields.All(t => !t.Entry.Property(t.Property).IsTemporary)
            && !changeSets.Any(IsDescribedByTemporary)
            && !linked.Any(l => HasTemporaryKey(l.To.Entry));

        internal static async Task<AuditCapture> CaptureAsync(ChangeTracker tracker, AuditModel configuration, CancellationToken ct)
        {
            if (tracker == null) throw new ArgumentNullException(nameof(tracker));
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            var capture = new AuditCapture(tracker.Context, configuration.Resolve(tracker.Context.Model));
            await capture.RunAsync(tracker, ct);
            return capture;
        }

        internal static async Task<AuditCapture> RecordAsync(DbContext context, AuditModel configuration, Type rootType,
            IEnumerable<object> rootIds, Func<object, IReadOnlyList<AuditChange>> changes, CancellationToken ct)
        {
            var capture = new AuditCapture(context, configuration.Resolve(context.Model));
            var root = capture.model.Entities.FirstOrDefault(e => e.Configuration.Root != null && e.EntityType.ClrType.IsAssignableFrom(rootType))
                       ?? throw new InvalidOperationException($"{rootType.Name} is not a root of the audit model.");
            var pk = root.EntityType.FindPrimaryKey().Properties;
            var commitId = Guid.NewGuid();
            var capturedAt = DateTime.UtcNow;
            foreach (var given in rootIds.Distinct())
            {
                var id = pk.Count == 1 ? ConvertTo(given, pk[0].ClrType) : given;
                var made = changes(given)?.ToList();
                if (made == null || made.Count == 0) continue;
                foreach (var change in made) capture.Mask(change);
                capture.changeSets.Add(new AuditChangeSet
                {
                    Id = Guid.CreateVersion7(), CommitId = commitId, CapturedAt = capturedAt, Root = root.Configuration.Name,
                    RootConfiguration = root.Configuration.Root, RootId = id, Changes = made, DomainEvents = Array.Empty<object>(),
                });
            }
            await capture.DescribeRootsAsync(ct);
            return capture;
        }

        /// <summary>A handler that names its own fields can't write a secret by mistake either.</summary>
        void Mask(AuditChange change)
        {
            var entity = model.Entities.FirstOrDefault(e => e.Names.Contains(change.Entity))?.Configuration;
            if (entity == null) return;
            var secret = entity.Rules.Where(r => r.Value.Secret).Select(r => entity.FieldName(r.Key)).ToHashSet(StringComparer.Ordinal);
            var own = entity.Rules.Where(r => r.Value.SecretKey != null).Select(r => (In: entity.FieldName(r.Key) + ".", r.Value.SecretKey)).ToList();
            var masked = change.Fields.Keys.Where(f => secret.Contains(f)
                || f.LastIndexOf('.') is >= 0 and var dot
                    && (own.FirstOrDefault(r => f.StartsWith(r.In, StringComparison.Ordinal)).SecretKey ?? model.Configuration.SecretKey)?.Invoke(f[(dot + 1)..]) == true).ToList();
            if (masked.Count == 0) return;
            change.Fields = change.Fields.Where(f => !masked.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            change.Masked = change.Masked.Concat(masked).Distinct().ToList();
        }

        /// <summary>
        /// Increases the version of every changed root that has one, in one statement per root type,
        /// and stamps the new value on each change set. A root inserted by this save starts at 1.
        /// Call it inside the transaction that will save the changes, right before saving: the
        /// statement locks the roots' rows (in key order, on PostgreSQL) until that transaction ends,
        /// so concurrent writers to one root get consecutive versions.
        /// </summary>
        public async Task BumpVersionsAsync(CancellationToken cancellationToken = default)
        {
            var versioned = changeSets.Where(s => s.RootConfiguration.VersionProperty != null).ToList();
            if (versioned.Count == 0) return;
            if (context.Database.CurrentTransaction == null)
                throw new InvalidOperationException(
                    "BumpVersionsAsync must run inside the transaction that saves the changes; begin one first.");

            foreach (var set in versioned.Where(s => s.RootEntry?.State == EntityState.Added))
            {
                var version = set.RootEntry.Property(set.RootConfiguration.VersionProperty);
                version.CurrentValue = ConvertTo(1L, version.Metadata.ClrType);
                set.Version = 1;
            }

            foreach (var group in versioned.Where(s => s.RootEntry?.State != EntityState.Added)
                         .GroupBy(s => s.RootConfiguration))
            {
                var rootType = model.Model.FindEntityType(group.Key.Entity.ClrType);
                var pk = rootType.FindPrimaryKey().Properties[0];
                var versionProperty = rootType.FindProperty(group.Key.VersionProperty);
                var byId = group.ToLookup(s => KeyString(s.RootId ?? s.RootEntry?.Property(pk.Name).CurrentValue));
                var ids = group.Select(s => s.RootId ?? s.RootEntry.Property(pk.Name).CurrentValue)
                    .Distinct().OrderBy(id => id).ToList();

                foreach (var chunk in ids.Chunk(ChunkSize))
                {
                    var rows = await QueryAsync(VersionBumpSql(rootType, pk, versionProperty, chunk.Length),
                        chunk.Select(id => ToProvider(pk, id)).ToList(), 2, cancellationToken);
                    foreach (var row in rows)
                    {
                        var id = FromProvider(pk, row[0]);
                        var version = Convert.ToInt64(row[1], CultureInfo.InvariantCulture);
                        foreach (var set in byId[KeyString(id)])
                        {
                            set.Version = version;
                            if (set.RootEntry != null)
                            {
                                var entry = set.RootEntry.Property(versionProperty.Name);
                                entry.CurrentValue = ConvertTo(version, versionProperty.ClrType);
                                entry.OriginalValue = entry.CurrentValue;
                                entry.IsModified = false;
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Fills in the keys and fields that were temporary at capture time, and returns the change
        /// sets. Throws while any is still temporary: call it after <c>SaveChanges</c> when the
        /// database generates keys, or before it otherwise (<see cref="KeysAreFinal"/>).
        /// </summary>
        public IReadOnlyList<AuditChangeSet> Complete()
        {
            using var detected = new DetectedOnce(context.ChangeTracker);
            foreach (var set in changeSets)
            {
                if (set.RootEntry != null)
                {
                    var key = KeyOf(set.RootEntry, original: false);
                    set.RootId = key.Count == 1 ? key.Values.First() : key.Values.ToArray();
                }
                foreach (var change in set.Changes)
                {
                    if (change.Entry != null && change.Key == null)
                        change.Key = KeyOf(change.Entry, change.Operation == AuditOperation.Removed);
                    if (change.LabelIsTemporary)
                    {
                        change.Label = Join(model.Find(change.Entry.Metadata).Configuration.LabelProperties, change.Entry, original: false);
                        change.LabelIsTemporary = false;
                    }
                    if (change.ReplacedEntry != null && change.ReplacedKey == null)
                        change.ReplacedKey = KeyOf(change.ReplacedEntry, original: true);
                }
                // A row of a JSON list is named by its own key, and by its holder's when that isn't the root itself.
                foreach (var change in set.Changes.Where(c => c.Key == null && c.RowKey != null))
                {
                    var key = new Dictionary<string, object>(StringComparer.Ordinal);
                    if (change.Holder.Entity != set.Root)
                        key[change.Holder.Entity] = change.Holder.Key.Count == 1 ? change.Holder.Key.Values.First() : KeyString(change.Holder.Key);
                    foreach (var (name, value) in change.RowKey) key[name] = value;
                    change.Key = key;
                }
            }

            foreach (var (change, field, entry, property) in temporaryFields)
            {
                var value = entry.Property(property);
                if (value.IsTemporary)
                    throw new InvalidOperationException($"{change.Entity}.{field} is still temporary; complete after saving.");
                var fields = (Dictionary<string, AuditFieldChange>)change.Fields;
                if (fields.TryGetValue(field, out var current))
                    fields[field] = current with { New = value.CurrentValue };
            }
            temporaryFields.Clear();
            foreach (var set in describedByTemporary) Describe(set, p => set.RootEntry.Property(p).CurrentValue, _ => null);
            describedByTemporary.Clear();
            foreach (var group in linked.GroupBy(l => l.Set))
                group.Key.Links = group.Key.Links.Concat(group.Select(l => new AuditLink(l.Type, IdOf(l.To))))
                    .DistinctBy(l => (l.Type, KeyString(l.Key))).ToList();
            linked.Clear();
            return changeSets;
        }

        // ---------------------------------------------------------------- capture

        async Task RunAsync(ChangeTracker tracker, CancellationToken ct)
        {
            tracker.DetectChanges();
            using var detected = new DetectedOnce(tracker);
            var entries = tracker.Entries().ToList();
            index = new TrackedIndex(entries);

            var raws = new List<RawChange>();
            var ownedFields = new Dictionary<EntityEntry, OwnedFields>();

            foreach (var entry in entries)
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                    continue;

                var entity = model.Find(entry.Metadata);
                if (entity?.Configuration.Excepted?.Invoke(entry.Entity) == true)
                    continue;
                if (entity != null)
                    raws.Add(Diff(entity, entry));
                else if (entry.Metadata.IsOwned())
                    CollectOwned(entry, ownedFields);
            }

            // Owned changes belong to their owner, which may itself be unchanged (a changed address
            // leaves the owning row untouched in the change tracker).
            var byEntry = raws.ToDictionary(r => r.Entry.Entity, ReferenceEqualityComparer.Instance);
            foreach (var (owner, owned) in ownedFields)
            {
                var entity = model.Find(owner.Metadata);
                if (entity == null) continue;
                var raw = byEntry.GetValueOrDefault(owner.Entity);
                if (raw == null)
                {
                    raw = Diff(entity, owner); // an unchanged owner: no fields of its own, but a label
                    raws.Add(raw);
                }
                foreach (var (path, name, old, @new) in owned.Values)
                    raw.Write(path, name, old, @new);
            }

            // Where does each change belong? Collect every walk first, so lookups for parents that
            // aren't loaded run as one query per entity type.
            var walks = new List<Walk>();
            foreach (var raw in raws)
                foreach (var path in raw.Entity.Paths)
                {
                    if (path.ForeignKeys.Count == 0)
                    {
                        walks.Add(Walk.Done(raw, path, original: false, new RootTarget(path, raw.Entry, null)));
                        continue;
                    }
                    var useOriginal = raw.Entry.State == EntityState.Deleted;
                    walks.Add(Walk.Start(raw, path, useOriginal, ForeignKeyValues(raw.Entry, path.ForeignKeys[0], useOriginal)));
                    if (raw.Entry.State == EntityState.Modified && ForeignKeyChanged(raw.Entry, path.ForeignKeys[0]))
                        walks.Add(Walk.Start(raw, path, original: true, ForeignKeyValues(raw.Entry, path.ForeignKeys[0], true)));
                }
            await ResolveAsync(walks, ct);

            var sets = new Dictionary<object, AuditChangeSet>();
            var commitId = Guid.NewGuid();
            var capturedAt = DateTime.UtcNow;

            AuditChangeSet SetFor(RootTarget target)
            {
                var identity = target.Entry != null
                    ? target.Entry.Entity
                    : (object)(target.Path.Root.Name + "\u001f" + KeyString(target.Id));
                if (sets.TryGetValue(identity, out var set)) return set;
                set = new AuditChangeSet
                {
                    Id = Guid.CreateVersion7(),
                    CommitId = commitId,
                    CapturedAt = capturedAt,
                    Root = target.Path.Root.Name,
                    RootConfiguration = target.Path.Root,
                    RootEntry = target.Entry,
                    RootId = target.Entry == null ? target.Id
                        : HasTemporaryKey(target.Entry) ? null
                        : target.Entry.Metadata.FindPrimaryKey().Properties is { Count: 1 } pk
                            ? target.Entry.Property(pk[0].Name).CurrentValue
                            : null,
                    RootKey = target.Path.Root.KeyProperty != null && target.Entry != null
                        ? target.Entry.Property(target.Path.Root.KeyProperty).CurrentValue
                        : null,
                    Changes = new List<AuditChange>(),
                };
                sets[identity] = set;
                return set;
            }

            foreach (var group in walks.GroupBy(w => w.Raw))
            {
                var raw = group.Key;
                var places = group.GroupBy(w => w.Path).Select(byPath =>
                {
                    var current = byPath.FirstOrDefault(w => !w.Original || raw.Entry.State == EntityState.Deleted)?.Target;
                    var moved = raw.Entry.State == EntityState.Deleted ? null : byPath.FirstOrDefault(w => w.Original);
                    return (Path: byPath.Key, Before: moved == null ? current : moved.Target, Current: current);
                }).ToList();
                var owners = places.Where(p => !raw.Entity.IsMember(p.Path) && !raw.Entity.IsOtherwise(p.Path)).ToList();

                foreach (var (path, wasIn, isIn) in places)
                {
                    var (before, current) = (wasIn, isIn);
                    if (raw.Entity.IsOtherwise(path))
                    {
                        if (owners.Any(p => p.Before != null)) before = null;
                        if (owners.Any(p => p.Current != null)) current = null;
                    }

                    if (SameRoot(before, current))
                    {
                        if (current != null && !(raw.Operation == AuditOperation.Modified && raw.Entity.IsMember(path)))
                            Changes(SetFor(current)).Add(raw.ToChange(raw.Operation, path, temporaryFields, this));
                        continue;
                    }

                    // Moved between roots, attached to one or detached from it (a foreign key set or nulled): it left the
                    // old root and joined the new one.
                    if (before != null) Changes(SetFor(before)).Add(raw.Detached(AuditOperation.Removed, path, this));
                    if (current != null) Changes(SetFor(current)).Add(raw.Detached(AuditOperation.Added, path, this));
                }
            }

            foreach (var set in sets.Values)
            {
                if (set.RootEntry != null && set.RootConfiguration.Unrecorded?.Invoke(set.RootEntry.Entity) == true) continue;
                var changes = Changes(set);
                FoldMatches(changes);
                foreach (var change in changes.Where(c => c.Rows != null).ToList())
                    foreach (var row in change.Rows)
                    {
                        row.Holder = change;
                        row.Order = change.Order;
                        changes.Add(row);
                    }
                changes.RemoveAll(c => c.Operation == AuditOperation.Modified && c.Fields.Count == 0 && c.Masked.Count == 0);
                CountImported(set, changes);
                CountMembers(set, changes);
                if (changes.Count == 0) continue;

                changes.Sort((a, b) =>
                {
                    var aRoot = a.Entry == set.RootEntry && a.Entry != null ? 0 : 1;
                    var bRoot = b.Entry == set.RootEntry && b.Entry != null ? 0 : 1;
                    if (aRoot != bRoot) return aRoot.CompareTo(bRoot);
                    if (a.Order != b.Order) return a.Order.CompareTo(b.Order);
                    if (a.RowKey == null != (b.RowKey == null)) return a.RowKey == null ? -1 : 1;
                    var byEntity = string.CompareOrdinal(a.Entity, b.Entity);
                    return byEntity != 0 ? byEntity : string.CompareOrdinal(KeyString(a.Key ?? a.RowKey), KeyString(b.Key ?? b.RowKey));
                });

                set.DomainEvents = changes.Select(c => c.Entry?.Entity)
                    .Prepend(set.RootEntry?.Entity)
                    .OfType<IGeneratesDomainEvents>()
                    .Distinct()
                    .SelectMany(e => e.Events.Cast<object>())
                    .ToList();
                changeSets.Add(set);
            }

            await DescribeRootsAsync(ct);
        }

        /// <summary>A root that an import creates says how many children it came with, not each of them.</summary>
        static void CountImported(AuditChangeSet set, List<AuditChange> changes)
        {
            var own = changes.FirstOrDefault(c => c.Entry != null && c.Entry == set.RootEntry);
            if (!set.RootConfiguration.CreatedByImport || own?.Operation != AuditOperation.Added) return;
            var fields = (Dictionary<string, AuditFieldChange>)own.Fields;
            foreach (var children in changes.Where(c => c != own).GroupBy(c => c.Entity))
                fields[children.Key + "Count"] = new AuditFieldChange(null, children.Count());
            changes.RemoveAll(c => c != own);
        }

        /// <summary>Very many rows that joined or left one root at once are a number, not a list.</summary>
        void CountMembers(AuditChangeSet set, List<AuditChange> changes)
        {
            foreach (var entity in model.Entities)
            {
                if (!entity.Configuration.MemberOf.TryGetValue(set.RootConfiguration.Entity.ClrType, out var limit)) continue;
                var members = changes.Where(c => entity.Names.Contains(c.Entity)).ToList();
                if (members.Count <= limit) continue;

                var own = changes.FirstOrDefault(c => c.Entity == set.Root);
                if (own == null)
                {
                    changes.Insert(0, own = new AuditChange(set.Root, AuditOperation.Modified, new Dictionary<string, AuditFieldChange>(StringComparer.Ordinal)) { Entry = set.RootEntry });
                    if (set.RootEntry == null) own.Key = RootKeyOf(set);
                }
                ((Dictionary<string, AuditFieldChange>)own.Fields)[entity.Name + "Count"] = new AuditFieldChange(null, new AuditRowCounts(
                    members.Count(c => c.Operation == AuditOperation.Added), 0, members.Count(c => c.Operation == AuditOperation.Removed)));
                changes.RemoveAll(c => entity.Names.Contains(c.Entity));
            }
        }

        /// <summary>The key of a root that isn't loaded, as its own change would have it.</summary>
        IReadOnlyDictionary<string, object> RootKeyOf(AuditChangeSet set)
        {
            var pk = model.Model.FindEntityType(set.RootConfiguration.Entity.ClrType).FindPrimaryKey().Properties;
            var values = set.RootId as object[] ?? new[] { set.RootId };
            return pk.Zip(values).ToDictionary(p => p.First.Name, p => p.Second, StringComparer.Ordinal);
        }

        static List<AuditChange> Changes(AuditChangeSet set) => (List<AuditChange>)set.Changes;

        static bool SameRoot(RootTarget a, RootTarget b)
        {
            if (a == null || b == null) return a == b;
            if (a.Path.Root != b.Path.Root) return false;
            if (a.Entry != null || b.Entry != null) return a.Entry == b.Entry;
            return KeyString(a.Id) == KeyString(b.Id);
        }

        RawChange Diff(ResolvedEntity entity, EntityEntry entry)
        {
            var softDelete = model.Configuration.SoftDeleteProperty;
            var flag = softDelete == null ? null : entry.Metadata.FindProperty(softDelete);

            var operation = entry.State switch
            {
                EntityState.Added => AuditOperation.Added,
                EntityState.Deleted => AuditOperation.Removed,
                _ when flag != null
                       && Equals(entry.Property(flag.Name).OriginalValue, false)
                       && Equals(entry.Property(flag.Name).CurrentValue, true) => AuditOperation.Removed,
                _ => AuditOperation.Modified,
            };

            var raw = new RawChange(entity, entry, operation, model.Configuration);
            // A row nobody sees any more says what it was, as one that is really deleted does. A root's page can still be opened.
            var gone = operation == AuditOperation.Removed && entity.Configuration.Root == null;
            foreach (var property in entry.Metadata.GetProperties())
            {
                if (!entity.IsAudited(property, model.Configuration)) continue;
                if (property == flag && operation != AuditOperation.Modified) continue; // "added" and "removed" say it
                var value = entry.Property(property.Name);
                var name = entity.Configuration.FieldName(property.Name);

                switch (entry.State)
                {
                    case EntityState.Added:
                        raw.Write(property.Name, name, null, Snapshot(property, value.CurrentValue));
                        if (value.IsTemporary) raw.TemporaryFields.Add((name, property.Name));
                        break;
                    case EntityState.Deleted:
                    case var _ when gone:
                        raw.Write(property.Name, name, value.OriginalValue, null);
                        break;
                    default:
                        raw.Snapshot[name] = (property.Name, value.CurrentValue);
                        if (!property.GetValueComparer().Equals(value.OriginalValue, value.CurrentValue))
                        {
                            var none = entity.Configuration.Rules.GetValueOrDefault(property.Name)?.WhenNone;
                            raw.Writer.Write(property.Name, name, value.OriginalValue ?? none?.Invoke(entry.Entity),
                                value.CurrentValue == null ? none?.Invoke(entry.Entity) : Snapshot(property, value.CurrentValue));
                            if (value.IsTemporary) raw.TemporaryFields.Add((name, property.Name)); // it now points at a record this save adds
                        }
                        break;
                }
            }

            if (entry.State is EntityState.Added or EntityState.Deleted || gone)
                foreach (var (path, name, value) in WithOf(entity, entry, index))
                    raw.Write(path, name, operation == AuditOperation.Removed ? value : null, operation == AuditOperation.Removed ? null : value);

            raw.Label = Join(entity.Configuration.LabelProperties, entry, operation == AuditOperation.Removed);
            if (entity.Configuration.MatchProperties != null)
                raw.MatchKey = Join(MatchProperties(entity), entry, operation == AuditOperation.Removed) ?? "";
            return raw;
        }

        /// <summary>What a row points at or owns, when it is loaded: also a parent that is removed with it.</summary>
        static EntityEntry Target(EntityEntry entry, string navigation, TrackedIndex index, bool original) =>
            entry.Reference(navigation).TargetEntry
            ?? (entry.Metadata.FindNavigation(navigation) is { IsOnDependent: true } to
                ? index.Find(to.ForeignKey.PrincipalKey, ForeignKeyValues(entry, to.ForeignKey, original))
                : null);

        /// <summary>The declared values of the records a row points at, those that are loaded.</summary>
        static IEnumerable<(string Path, string Name, object Value)> WithOf(ResolvedEntity entity, EntityEntry entry, TrackedIndex index)
        {
            foreach (var path in entity.Configuration.With)
            {
                var dot = path.IndexOf('.');
                if (Target(entry, path[..dot], index, original: false) is not { } target) continue;
                yield return (path, entity.Configuration.FieldName(path), target.Property(path[(dot + 1)..]).CurrentValue);
            }
        }

        /// <summary>
        /// An owned entry's fields, under its top-level owner, with a dotted prefix. A replaced owned
        /// instance (the old one deleted, the new one added under the same key) is compared field
        /// by field, so only what really changed is written.
        /// </summary>
        void CollectOwned(EntityEntry entry, Dictionary<EntityEntry, OwnedFields> ownedFields)
        {
            var (owner, prefix) = OwnerOf(entry);
            if (owner == null) return;
            var entity = model.Find(owner.Metadata);
            if (entity == null) return;

            if (!ownedFields.TryGetValue(owner, out var owned))
                ownedFields[owner] = owned = new OwnedFields();
            if (!owned.Groups.TryGetValue(prefix, out var group))
                owned.Groups[prefix] = group = new List<EntityEntry>();
            group.Add(entry);

            // Recompute the whole group each time: the pair of a replacement arrives in either order.
            owned.Clear(prefix);

            var deleted = group.FirstOrDefault(e => e.State == EntityState.Deleted);
            var added = group.FirstOrDefault(e => e.State == EntityState.Added);
            var modified = group.FirstOrDefault(e => e.State == EntityState.Modified);

            foreach (var property in entry.Metadata.GetProperties())
            {
                if (property.IsPrimaryKey() || property.GetContainingForeignKeys().Any(fk => fk.IsOwnership)) continue;
                var clrPath = prefix + "." + property.Name;
                if (model.Configuration.IgnoredPropertyNames.Contains(property.Name)
                    || entity.Configuration.Ignored.Contains(clrPath)
                    || entity.Configuration.Ignored.Contains(prefix))
                    continue;

                var name = entity.Configuration.FieldName(clrPath);
                var comparer = property.GetValueComparer();
                object old, @new;
                if (modified != null)
                {
                    old = modified.Property(property.Name).OriginalValue;
                    @new = modified.Property(property.Name).CurrentValue;
                }
                else
                {
                    old = deleted?.Property(property.Name).OriginalValue;
                    @new = added?.Property(property.Name).CurrentValue;
                }
                if (comparer.Equals(old, @new)) continue;
                owned.Add(prefix, clrPath, name, old, Snapshot(property, @new));
            }
        }

        (EntityEntry Owner, string Prefix) OwnerOf(EntityEntry entry)
        {
            var ownership = entry.Metadata.FindOwnership();
            if (ownership == null) return (null, null);
            var useOriginal = entry.State == EntityState.Deleted;
            var owner = index.Find(ownership.PrincipalKey, ForeignKeyValues(entry, ownership, useOriginal));
            if (owner == null) return (null, null);

            var navigation = ownership.PrincipalToDependent?.Name ?? entry.Metadata.ShortName();
            if (ownership.PrincipalToDependent?.IsCollection == true)
            {
                var own = entry.Metadata.FindPrimaryKey().Properties
                    .Where(p => !ownership.Properties.Contains(p))
                    .Select(p => useOriginal ? entry.Property(p.Name).OriginalValue : entry.Property(p.Name).CurrentValue);
                navigation += "[" + KeyString(own.ToArray()) + "]";
            }

            if (!owner.Metadata.IsOwned() || model.Find(owner.Metadata) != null) return (owner, navigation);
            var (top, prefix) = OwnerOf(owner);
            return (top, prefix == null ? null : prefix + "." + navigation);
        }

        /// <summary>
        /// Folds a removed and an added row with the same match key into one modification: rows an
        /// application replaces instead of updating would otherwise read as "removed X, added X".
        /// </summary>
        static void FoldMatches(List<AuditChange> changes)
        {
            var candidates = changes.Where(c => c.Match != null && c.Operation != AuditOperation.Modified)
                .GroupBy(c => (c.Entity, c.Match.Key));
            foreach (var group in candidates)
            {
                var removed = group.Where(c => c.Operation == AuditOperation.Removed).ToList();
                var added = group.Where(c => c.Operation == AuditOperation.Added).ToList();
                if (removed.Count + added.Count > 2)
                {
                    // Several rows share the key: those that came back exactly as they were are no change, and the rest may be one pair.
                    foreach (var gone in removed.ToList())
                    {
                        if (added.FirstOrDefault(a => NoDifference(Compare(gone.Match, a.Match))) is not { } back) continue;
                        removed.Remove(gone);
                        added.Remove(back);
                        changes.Remove(gone);
                        changes.Remove(back);
                    }
                }
                if (removed.Count != 1 || added.Count != 1) continue;

                var (old, @new) = (removed[0], added[0]);
                var writer = Compare(old.Match, @new.Match);
                changes.Remove(old);
                changes.Remove(@new);
                if (NoDifference(writer)) continue; // replaced by an identical row: nothing happened

                @new.Operation = AuditOperation.Modified;
                @new.Take(writer);
                @new.ReplacedEntry = old.Entry;
                @new.ReplacedKey = old.Key;
                changes.Add(@new);
            }
        }

        static AuditFieldWriter Compare(MatchInfo old, MatchInfo @new)
        {
            var writer = new AuditFieldWriter(old.Entity, old.Model);
            foreach (var name in old.Snapshot.Keys.Union(@new.Snapshot.Keys))
            {
                var had = old.Snapshot.TryGetValue(name, out var before);
                @new.Snapshot.TryGetValue(name, out var after);
                writer.Write(had ? before.Path : after.Path, name, before.Value, after.Value);
            }
            return writer;
        }

        static bool NoDifference(AuditFieldWriter writer) => writer.Fields.Count == 0 && writer.Masked.Count == 0 && writer.Rows.Count == 0;

        /// <summary>With the owner's key for a row of an owned list: in another root's history the rows of several owners meet.</summary>
        static IReadOnlyList<string> MatchProperties(ResolvedEntity entity)
        {
            var properties = entity.Configuration.MatchProperties;
            return entity.EntityType.FindOwnership() is { IsUnique: false } ownership && !entity.EntityType.IsMappedToJson()
                ? ownership.Properties.Select(p => p.Name).Concat(properties).ToList()
                : properties;
        }

        static object Snapshot(IProperty property, object value) =>
            value == null ? null : property.GetValueComparer().Snapshot(value);

        bool LabelIsTemporary(EntityEntry entry) =>
            model.Find(entry.Metadata).Configuration.LabelProperties.Any(p => ValueAt(entry, p, original: false)?.IsTemporary == true);

        /// <summary>A property of a row, or of what it owns or points at: <c>"Lot.ProductId"</c>. Null when that isn't loaded.</summary>
        PropertyEntry ValueAt(EntityEntry entry, string path, bool original)
        {
            var names = path.Split('.');
            foreach (var navigation in names[..^1])
                if ((entry = Target(entry, navigation, index, original)) == null) return null;
            return entry.Metadata.FindProperty(names[^1]) == null ? null : entry.Property(names[^1]);
        }

        string Join(IReadOnlyList<string> properties, EntityEntry entry, bool original)
        {
            if (properties == null || properties.Count == 0) return null;
            var parts = properties
                .Select(p => ValueAt(entry, p, original) is not { } value ? null : original ? value.OriginalValue : value.CurrentValue)
                .Where(v => v != null)
                .Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))
                .ToList();
            return parts.Count == 0 ? null : string.Join(" / ", parts);
        }

        // ---------------------------------------------------------------- roots

        static object[] ForeignKeyValues(EntityEntry entry, IForeignKey fk, bool original) =>
            fk.Properties.Select(p => original ? entry.Property(p.Name).OriginalValue : entry.Property(p.Name).CurrentValue).ToArray();

        static bool ForeignKeyChanged(EntityEntry entry, IForeignKey fk) =>
            fk.Properties.Any(p => !p.GetValueComparer().Equals(entry.Property(p.Name).OriginalValue, entry.Property(p.Name).CurrentValue));

        async Task ResolveAsync(List<Walk> walks, CancellationToken ct)
        {
            while (true)
            {
                foreach (var walk in walks.Where(w => w.Pending))
                    Advance(walk);

                var waiting = walks.Where(w => w.Pending && w.NeedsLookup).ToList();
                if (waiting.Count == 0) break;

                foreach (var group in waiting.GroupBy(w => w.Path.ForeignKeys[w.Hop].PrincipalKey))
                {
                    var key = group.Key;
                    if (key.Properties.Count != 1)
                        throw new NotSupportedException(
                            $"Finding the audit root of {group.First().Path.ForeignKeys[0].DeclaringEntityType.ShortName()} needs a lookup by " +
                            $"{key.DeclaringEntityType.ShortName()}'s composite key, which isn't supported. Load the parent first.");

                    var principal = group.First().Path.ForeignKeys[group.First().Hop].PrincipalEntityType;
                    var wanted = new List<IProperty> { key.Properties[0] };
                    foreach (var p in principal.FindPrimaryKey().Properties) if (!wanted.Contains(p)) wanted.Add(p);
                    foreach (var walk in group.Where(w => w.Hop + 1 < w.Path.ForeignKeys.Count))
                        foreach (var p in walk.Path.ForeignKeys[walk.Hop + 1].Properties)
                            if (!wanted.Contains(p)) wanted.Add(p);

                    var values = group.Select(w => w.Values[0]).Distinct().ToList();
                    var rows = await LookupAsync(principal, key.Properties[0], values, wanted, ct);
                    foreach (var walk in group)
                        walk.Arrive(rows.TryGetValue(KeyString(walk.Values[0]), out var row) ? row : null);
                }
            }
        }

        /// <summary>Moves a walk as far as the tracked entities take it.</summary>
        void Advance(Walk walk)
        {
            while (walk.Pending && !walk.NeedsLookup)
            {
                if (walk.Row != null)
                {
                    // A looked-up row: finish, or step to its own parent.
                    var fk = walk.Path.ForeignKeys[walk.Hop];
                    if (walk.Hop == walk.Path.ForeignKeys.Count - 1)
                    {
                        var pk = fk.PrincipalEntityType.FindPrimaryKey().Properties;
                        walk.Finish(new RootTarget(walk.Path, null, pk.Count == 1 ? walk.Row[pk[0]] : pk.Select(p => walk.Row[p]).ToArray()));
                        break;
                    }
                    var next = walk.Path.ForeignKeys[walk.Hop + 1];
                    walk.Step(next.Properties.Select(p => walk.Row[p]).ToArray());
                    continue;
                }

                if (walk.Values.Any(v => v == null))
                {
                    walk.Finish(null); // no parent: an orphan, as far as this root is concerned
                    break;
                }

                var hop = walk.Path.ForeignKeys[walk.Hop];
                var found = index.Find(hop.PrincipalKey, walk.Values);
                var last = walk.Hop == walk.Path.ForeignKeys.Count - 1;
                if (found != null)
                {
                    if (last)
                    {
                        walk.Finish(new RootTarget(walk.Path, found, null));
                        break;
                    }
                    walk.Step(ForeignKeyValues(found, walk.Path.ForeignKeys[walk.Hop + 1], found.State == EntityState.Deleted));
                    continue;
                }

                if (last && hop.PrincipalKey.IsPrimaryKey())
                {
                    walk.Finish(new RootTarget(walk.Path, null, walk.Values.Length == 1 ? walk.Values[0] : walk.Values));
                    break;
                }
                walk.NeedsLookup = true;
            }
        }

        /// <summary>The business key, title, scope and links of every changed root, read once per type when it isn't tracked.</summary>
        async Task DescribeRootsAsync(CancellationToken ct)
        {
            var described = new Dictionary<AuditChangeSet, Dictionary<IProperty, object>>();
            foreach (var set in changeSets.Where(s => s.RootEntry != null))
            {
                if (IsDescribedByTemporary(set)) describedByTemporary.Add(set); // a new record that names another new one
                var removed = set.RootEntry.State == EntityState.Deleted;
                Describe(set, p => removed ? set.RootEntry.Property(p).OriginalValue : set.RootEntry.Property(p).CurrentValue,
                    p => set.RootEntry.State == EntityState.Modified ? set.RootEntry.Property(p).OriginalValue : null);
            }

            var missing = changeSets.Where(s => s.RootEntry == null && s.RootId != null
                && (s.RootConfiguration.DescribingProperties.Any() || s.RootConfiguration.LinkedRoots.Count > 0));
            foreach (var group in missing.GroupBy(s => s.RootConfiguration))
            {
                var type = model.Model.FindEntityType(group.Key.Entity.ClrType);
                var pk = type.FindPrimaryKey().Properties;
                if (pk.Count != 1) continue;
                var columns = group.Key.DescribingProperties.Select(type.FindProperty)
                    .Concat(model.Find(type).LinkPaths.SelectMany(l => l.Path.ForeignKeys[0].Properties)).Prepend(pk[0]).Distinct().ToList();
                var rows = await LookupAsync(type, pk[0], group.Select(s => s.RootId).Distinct().ToList(), columns, ct);
                foreach (var set in group)
                    if (rows.TryGetValue(KeyString(set.RootId), out var row))
                    {
                        Describe(set, p => row[type.FindProperty(p)], _ => null);
                        described[set] = row;
                    }
            }
            await LinkRootsAsync(described, ct);
        }

        /// <summary>The roots that each changed root belongs to, by its foreign keys; the old one as well when it moved.</summary>
        async Task LinkRootsAsync(Dictionary<AuditChangeSet, Dictionary<IProperty, object>> rows, CancellationToken ct)
        {
            var walks = new List<(AuditChangeSet Set, string Type, Walk Walk)>();
            foreach (var set in changeSets)
                foreach (var (type, path) in model.Find(model.Model.FindEntityType(set.RootConfiguration.Entity.ClrType)).LinkPaths)
                {
                    var first = path.ForeignKeys[0];
                    void To(object[] values) => walks.Add((set, type, Walk.Start(null, path, false, values)));
                    if (set.RootEntry is { } entry)
                    {
                        To(ForeignKeyValues(entry, first, original: entry.State == EntityState.Deleted));
                        if (entry.State == EntityState.Modified && ForeignKeyChanged(entry, first)) To(ForeignKeyValues(entry, first, original: true));
                    }
                    else if (rows.TryGetValue(set, out var row)) To(first.Properties.Select(p => row[p]).ToArray());
                }
            if (walks.Count == 0) return;
            index ??= new TrackedIndex(new List<EntityEntry>()); // recorded by hand: nothing was tracked
            await ResolveAsync(walks.Select(w => w.Walk).ToList(), ct);
            linked.AddRange(walks.Where(w => w.Walk.Target != null).Select(w => (w.Set, w.Type, w.Walk.Target)));
        }

        static object IdOf(RootTarget root)
        {
            if (root.Entry == null) return root.Id;
            var key = KeyOf(root.Entry, original: root.Entry.State == EntityState.Deleted);
            return key.Count == 1 ? key.Values.First() : key.Values.ToArray();
        }

        static bool IsDescribedByTemporary(AuditChangeSet set) =>
            set.RootEntry != null && set.RootConfiguration.DescribingProperties.Any(p => set.RootEntry.Property(p).IsTemporary);

        static void Describe(AuditChangeSet set, Func<string, object> value, Func<string, object> before)
        {
            var root = set.RootConfiguration;
            if (root.KeyProperty != null) set.RootKey = value(root.KeyProperty);
            if (root.TitleProperty != null) set.RootTitle = value(root.TitleProperty);
            if (root.Scope.Count > 0)
                set.Scope = root.Scope.ToDictionary(p => p.Name, p => value(p.Property), StringComparer.Ordinal);
            set.Links = root.Links
                .SelectMany(l => Each(value(l.Property)).Concat(Each(before(l.Property))).Select(key => new AuditLink(l.Type, key)))
                .DistinctBy(l => (l.Type, KeyString(l.Key))).ToList();

            static IEnumerable<object> Each(object key) => key switch
            {
                null => Array.Empty<object>(),
                string => new[] { key },
                IEnumerable keys => keys.Cast<object>().Where(k => k != null),
                _ => new[] { key },
            };
        }

        // ---------------------------------------------------------------- SQL

        async Task<Dictionary<string, Dictionary<IProperty, object>>> LookupAsync(IEntityType type, IProperty by,
            IReadOnlyList<object> values, List<IProperty> columns, CancellationToken ct)
        {
            var sql = context.GetService<ISqlGenerationHelper>();
            var table = Table(type);
            var result = new Dictionary<string, Dictionary<IProperty, object>>();
            foreach (var chunk in values.Chunk(ChunkSize))
            {
                var text = $"SELECT {string.Join(", ", columns.Select(c => sql.DelimitIdentifier(Column(c, table))))} " +
                           $"FROM {sql.DelimitIdentifier(table.Name, table.Schema)} " +
                           $"WHERE {sql.DelimitIdentifier(Column(by, table))} IN ({Parameters(chunk.Length)})";
                var rows = await QueryAsync(text, chunk.Select(v => ToProvider(by, v)).ToList(), columns.Count, ct);
                foreach (var row in rows)
                {
                    var values2 = new Dictionary<IProperty, object>();
                    for (var i = 0; i < columns.Count; i++) values2[columns[i]] = FromProvider(columns[i], row[i]);
                    result[KeyString(values2[by])] = values2;
                }
            }
            return result;
        }

        string VersionBumpSql(IEntityType type, IProperty pk, IProperty version, int count)
        {
            var sql = context.GetService<ISqlGenerationHelper>();
            var table = Table(type);
            var name = sql.DelimitIdentifier(table.Name, table.Schema);
            var id = sql.DelimitIdentifier(Column(pk, table));
            var v = sql.DelimitIdentifier(Column(version, table));
            var provider = context.Database.ProviderName ?? "";

            if (provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
                // Lock in key order first, so two writers touching the same roots can't deadlock.
                return $"WITH locked AS (SELECT {id} FROM {name} WHERE {id} IN ({Parameters(count)}) ORDER BY {id} FOR UPDATE) " +
                       $"UPDATE {name} AS t SET {v} = COALESCE(t.{v}, 0) + 1 FROM locked WHERE t.{id} = locked.{id} " +
                       $"RETURNING t.{id}, t.{v}";
            if (provider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
                return $"UPDATE {name} SET {v} = COALESCE({v}, 0) + 1 WHERE {id} IN ({Parameters(count)}) RETURNING {id}, {v}";
            if (provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase))
                return $"UPDATE {name} SET {v} = COALESCE({v}, 0) + 1 OUTPUT INSERTED.{id}, INSERTED.{v} WHERE {id} IN ({Parameters(count)})";
            throw new NotSupportedException($"Audit versions aren't supported on {provider}.");
        }

        async Task<List<object[]>> QueryAsync(string text, IReadOnlyList<object> parameters, int columns, CancellationToken ct)
        {
            var database = context.Database;
            var connection = database.GetDbConnection();
            var opened = connection.State != ConnectionState.Open;
            if (opened) await database.OpenConnectionAsync(ct);
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = text;
                command.Transaction = database.CurrentTransaction?.GetDbTransaction();
                var timeout = database.GetCommandTimeout();
                if (timeout.HasValue) command.CommandTimeout = timeout.Value;
                for (var i = 0; i < parameters.Count; i++)
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "@p" + i;
                    parameter.Value = parameters[i] ?? DBNull.Value;
                    command.Parameters.Add(parameter);
                }

                var rows = new List<object[]>();
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var row = new object[columns];
                    for (var i = 0; i < columns; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    rows.Add(row);
                }
                return rows;
            }
            finally
            {
                if (opened) await database.CloseConnectionAsync();
            }
        }

        static string Parameters(int count) => string.Join(", ", Enumerable.Range(0, count).Select(i => "@p" + i));

        static StoreObjectIdentifier Table(IEntityType type)
        {
            var name = type.GetTableName()
                ?? throw new NotSupportedException($"{type.ShortName()} isn't mapped to a table.");
            return StoreObjectIdentifier.Table(name, type.GetSchema());
        }

        static string Column(IProperty property, StoreObjectIdentifier table) =>
            property.GetColumnName(table)
            ?? throw new NotSupportedException($"{property.DeclaringType.ShortName()}.{property.Name} has no column in {table.Name}.");

        static object ToProvider(IProperty property, object value)
        {
            var converter = property.GetTypeMapping().Converter;
            return converter == null || value == null ? value : converter.ConvertToProvider(value);
        }

        static object FromProvider(IProperty property, object value)
        {
            if (value == null || value is DBNull) return null;
            var converter = property.GetTypeMapping().Converter;
            if (converter != null) return converter.ConvertFromProvider(value);
            return ConvertTo(value, property.ClrType);
        }

        static object ConvertTo(object value, Type type)
        {
            var target = Nullable.GetUnderlyingType(type) ?? type;
            if (value == null || target.IsInstanceOfType(value)) return value;
            if (target == typeof(Guid)) return value is string s ? Guid.Parse(s) : value;
            return value is IConvertible ? Convert.ChangeType(value, target, CultureInfo.InvariantCulture) : value;
        }

        // ---------------------------------------------------------------- keys

        static bool HasTemporaryKey(EntityEntry entry) =>
            entry != null && KeyProperties(entry.Metadata).Any(p => entry.Property(p.Name).IsTemporary);

        /// <summary>
        /// What tells a row apart. For an owned one: without its owner's key, and nothing at all when it is kept inside
        /// its owner's JSON, where only its position would.
        /// </summary>
        static IEnumerable<IProperty> KeyProperties(IEntityType type)
        {
            if (type.IsMappedToJson()) return Array.Empty<IProperty>();
            var properties = type.FindPrimaryKey().Properties;
            var ownership = type.FindOwnership();
            return ownership == null || ownership.IsUnique ? properties : properties.Except(ownership.Properties);
        }

        static IReadOnlyDictionary<string, object> KeyOf(EntityEntry entry, bool original)
        {
            var key = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var property in KeyProperties(entry.Metadata))
            {
                var value = entry.Property(property.Name);
                if (!original && value.IsTemporary)
                    throw new InvalidOperationException(
                        $"{entry.Metadata.ShortName()}'s key is still temporary; complete the audit after saving.");
                key[property.Name] = original ? value.OriginalValue : value.CurrentValue;
            }
            return key;
        }

        /// <summary>A comparable form of a key value: numbers by value, whatever their CLR type.</summary>
        internal static string KeyString(object value) => value switch
        {
            null => "\u0000",
            IReadOnlyDictionary<string, object> map => string.Join("\u001f", map.Values.Select(KeyString)),
            object[] parts => string.Join("\u001f", parts.Select(KeyString)),
            string s => s,
            Guid g => g.ToString("D"),
            DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
            IConvertible c when IsNumber(value) => Convert.ToDecimal(c, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };

        static bool IsNumber(object value) => value is byte or sbyte or short or ushort or int or uint or long or ulong or decimal;

        // ---------------------------------------------------------------- helpers

        /// <summary>
        /// Reading what a row owns or points at makes EF look for changes again, through everything that hangs on its
        /// parent: with a thousand children, a million looks. The capture has looked once and changes nothing itself.
        /// </summary>
        readonly struct DetectedOnce : IDisposable
        {
            readonly ChangeTracker tracker;
            readonly bool before;

            public DetectedOnce(ChangeTracker tracker)
            {
                this.tracker = tracker;
                before = tracker.AutoDetectChangesEnabled;
                tracker.AutoDetectChangesEnabled = false;
            }

            public void Dispose() => tracker.AutoDetectChangesEnabled = before;
        }

        sealed class TrackedIndex
        {
            readonly List<EntityEntry> entries;
            readonly Dictionary<IKey, Dictionary<string, EntityEntry>> byKey = new();

            public TrackedIndex(List<EntityEntry> entries) => this.entries = entries;

            public EntityEntry Find(IKey key, object[] values)
            {
                if (!byKey.TryGetValue(key, out var map))
                {
                    map = new Dictionary<string, EntityEntry>();
                    foreach (var entry in entries)
                    {
                        if (!key.DeclaringEntityType.IsAssignableFrom(entry.Metadata)) continue;
                        var current = key.Properties.Select(p => entry.Property(p.Name).CurrentValue).ToArray();
                        map[KeyString(current)] = entry;
                        if (entry.State == EntityState.Deleted || entry.State == EntityState.Modified)
                            map.TryAdd(KeyString(key.Properties.Select(p => entry.Property(p.Name).OriginalValue).ToArray()), entry);
                    }
                    byKey[key] = map;
                }
                return map.TryGetValue(KeyString(values), out var found) ? found : null;
            }
        }

        sealed class OwnedFields
        {
            readonly Dictionary<string, List<(string Path, string Name, object Old, object New)>> byPrefix = new(StringComparer.Ordinal);

            public Dictionary<string, List<EntityEntry>> Groups { get; } = new(StringComparer.Ordinal);

            public IEnumerable<(string Path, string Name, object Old, object New)> Values => byPrefix.Values.SelectMany(v => v);

            public void Clear(string prefix) => byPrefix.Remove(prefix);

            public void Add(string prefix, string path, string name, object old, object @new)
            {
                if (!byPrefix.TryGetValue(prefix, out var values)) byPrefix[prefix] = values = new();
                values.Add((path, name, old, @new));
            }
        }

        sealed class RootTarget
        {
            public RootTarget(AuditRootPath path, EntityEntry entry, object id)
            {
                Path = path;
                Entry = entry;
                Id = id;
            }

            public AuditRootPath Path { get; }
            public EntityEntry Entry { get; }
            public object Id { get; }
        }

        sealed class Walk
        {
            public RawChange Raw { get; private init; }
            public AuditRootPath Path { get; private init; }
            public bool Original { get; private init; }
            public int Hop { get; private set; }
            public object[] Values { get; private set; }
            public Dictionary<IProperty, object> Row { get; private set; }
            public bool Pending { get; private set; } = true;
            public bool NeedsLookup { get; set; }
            public RootTarget Target { get; private set; }

            public static Walk Start(RawChange raw, AuditRootPath path, bool original, object[] values) =>
                new() { Raw = raw, Path = path, Original = original, Values = values };

            public static Walk Done(RawChange raw, AuditRootPath path, bool original, RootTarget target) =>
                new() { Raw = raw, Path = path, Original = original, Pending = false, Target = target };

            public void Step(object[] values)
            {
                Hop++;
                Values = values;
                Row = null;
            }

            public void Arrive(Dictionary<IProperty, object> row)
            {
                NeedsLookup = false;
                if (row == null) Finish(null);
                else Row = row;
            }

            public void Finish(RootTarget target)
            {
                Target = target;
                Pending = false;
                NeedsLookup = false;
            }
        }

        sealed class RawChange
        {
            public RawChange(ResolvedEntity entity, EntityEntry entry, AuditOperation operation, AuditModel configuration)
            {
                Writer = new AuditFieldWriter(entity.Configuration, configuration);
                Entity = entity;
                Entry = entry;
                Operation = operation;
            }

            public ResolvedEntity Entity { get; }
            public EntityEntry Entry { get; }
            public AuditOperation Operation { get; }
            public AuditFieldWriter Writer { get; }

            /// <summary>Every audited value (current, or original for a removal) by audit name, for match folding.</summary>
            public Dictionary<string, (string Path, object Value)> Snapshot { get; } = new(StringComparer.Ordinal);

            public List<(string Field, string Property)> TemporaryFields { get; } = new();
            public string Label { get; set; }
            public string MatchKey { get; set; }

            public void Write(string path, string name, object old, object @new)
            {
                Snapshot[name] = (path, Operation == AuditOperation.Removed ? old : @new);
                Writer.Write(path, name, old, @new);
            }

            public AuditChange ToChange(AuditOperation operation, AuditRootPath path, List<(AuditChange, string, EntityEntry, string)> temporary, AuditCapture capture)
            {
                var change = New(operation, path, Writer, capture);
                foreach (var (field, property) in TemporaryFields)
                    temporary.Add((change, field, Entry, property));
                return change;
            }

            /// <summary>The whole row, as it left one root (its original values) or joined another (its current ones).</summary>
            public AuditChange Detached(AuditOperation operation, AuditRootPath path, AuditCapture capture)
            {
                var writer = new AuditFieldWriter(Entity.Configuration, capture.model.Configuration);
                var temporary = new List<(string Field, string Property)>();
                foreach (var property in Entry.Metadata.GetProperties())
                {
                    if (!Entity.IsAudited(property, capture.model.Configuration) || property.Name == capture.model.Configuration.SoftDeleteProperty) continue;
                    var value = Entry.Property(property.Name);
                    var name = Entity.Configuration.FieldName(property.Name);
                    if (operation == AuditOperation.Removed) writer.Write(property.Name, name, value.OriginalValue, null);
                    else writer.Write(property.Name, name, null, Snapshot(property, value.CurrentValue));
                    if (operation == AuditOperation.Added && value.IsTemporary) temporary.Add((name, property.Name));
                }
                foreach (var (from, name, value) in WithOf(Entity, Entry, capture.index))
                    writer.Write(from, name, operation == AuditOperation.Removed ? value : null, operation == AuditOperation.Removed ? null : value);
                var change = New(operation, path, writer, capture);
                foreach (var (field, property) in temporary) capture.temporaryFields.Add((change, field, Entry, property));
                if (operation == AuditOperation.Removed)
                    change.Key = KeyOf(Entry, original: true);
                return change;
            }

            AuditChange New(AuditOperation operation, AuditRootPath path, AuditFieldWriter writer, AuditCapture capture)
            {
                var change = new AuditChange
                {
                    Entity = Entity.NameOf(Entry.Entity),
                    Label = Label,
                    LabelIsTemporary = operation != AuditOperation.Removed
                                       && capture.LabelIsTemporary(Entry),
                    Operation = operation,
                    Entry = Entry,
                    Order = Entity.Configuration.Order,
                    Match = MatchKey == null ? null : new MatchInfo(MatchKey, Snapshot, Entity.Configuration, capture.model.Configuration),
                };
                change.Take(writer);
                foreach (var field in Entity.FieldsLeadingTo(path)) ((Dictionary<string, AuditFieldChange>)change.Fields).Remove(field);
                if (!HasTemporaryKey(Entry) || operation == AuditOperation.Removed)
                    change.Key = KeyOf(Entry, operation == AuditOperation.Removed || Entry.State == EntityState.Deleted);
                return change;
            }
        }
    }

    internal sealed record MatchInfo(string Key, IReadOnlyDictionary<string, (string Path, object Value)> Snapshot,
        AuditEntityConfiguration Entity, AuditModel Model);
}
