# Aggregate audit — change sets per aggregate root

> Packages: **`SimplyWorks.EfCoreExtensions`** and **`SimplyWorks.EfCoreExtensions.PgSql`** (same source)
> Namespace: `SW.EfCoreExtensions`
> Entry points: `AuditModel.Configure`, `ChangeTracker.CaptureChangeSetsAsync`

`CapturePendingAuditDiffs` ([AUDIT.md](AUDIT.md)) gives one entry per changed entity. That answers "what happened to this row". It doesn't answer "what happened to this order", once the order's lines, parcels and parcel contents live in tables of their own.

The aggregate audit answers that. One `SaveChanges` produces **one change set per aggregate root it touched**, holding the root's own change and the changes of every audited entity under it, with only the fields that changed.

It only captures. Where the change sets go (a table, an outbox, object storage, a message) is up to the application.

## Configure

```csharp
public class ShopContext : DbContext
{
    public static readonly AuditModel Audit = AuditModel.Configure(a =>
    {
        a.IgnoreProperties("CreatedOn", "CreatedBy", "ModifiedOn", "ModifiedBy");
        a.SoftDelete("Deleted");

        a.Root<Order>("order", key: o => o.Number, version: o => o.ChangeVersion);
        a.Entity<OrderLine>("line").Label(l => l.Sku).MatchBy(l => l.Sku);
        a.Entity<Parcel>().Label(p => p.Number);
        a.Entity<ParcelItem>("parcelItem").Label(i => new { i.Sku, i.Location });
    });
}
```

- **Only listed entity types are audited.** An entity that isn't a root belongs to every root reachable by following its foreign keys from dependent to principal. It takes the shortest path to each root, through any type, listed or not. `ParcelItem → Parcel → Order` needs no code. An entity with no path to a root is refused when the model is first used.
- **Owned types** (`OwnsOne`, `OwnsMany`, JSON columns) are folded into their owner as dotted fields: `shipTo.city`, `lines[3].sku`.
- **An owned list can be an entity of its own.** `Entity<Agreement>("agreement").Label(x => x.Service).MatchBy(x => x.Service)` on an `OwnsMany` writes each row as a change, with its label, instead of `agreements[812].tariffId`. It works for a list in its own table and for one inside the owner's JSON, where a row has no key and only the label and match key tell it apart. A class owned in two lists gets a name in each: `.NamedIn("Billing.Contacts", "billingContact")`.
- **An entity with foreign keys to several roots is in the history of each,** and each names the others: a buyer's agreement shows its tariff in the buyer's history and its buyer in the tariff's. Only the key that leads to the history being read is left out. `.Within<Buyer>()` keeps an entity to the history of the roots it names: a product doesn't need to list every order line that refers to it.
- **`.UnrecordedWhile(b => b.Status == Unconfirmed)`:** a record that is thrown away with its data unless something confirms it has no history until then.
- **`.Except(r => r.Type == "SessionId")`:** rows the application keeps for itself among what people enter are never written.
- **`.NamedWhen(f => f.Amount < 0, "refund")`:** one class that holds two things has a name for each, so a reader can tell them apart, or be shown one of them.
- **`.MemberOf<Bill>()`: a history of its own elsewhere.** A fee belongs to its job, and is on a bill for a while: the bill's history shows it joining and leaving, not its price changing. More than 200 rows in one save (or the limit you give) become one field of the bill: `feeCount: AuditRowCounts(Added, Modified, Removed)`.
- **`.Otherwise<Client>()`: only while no other root has it.** A fee without a job is in the client's history, and moves to the job's when it gets one.
- **The configuration lives outside the EF model on purpose.** Custom model annotations would be written into every migration snapshot.

| Option | Effect |
|---|---|
| `Root<T>(name, key, version)` | An aggregate root. `key` is a business key reported beside the primary key. `version` is an `int`/`long` column that `BumpVersionsAsync` increases by one per change set. |
| `Entity<T>(name)` | An audited entity. The name defaults to the camelCased type name. |
| `.Label(x => ...)` | Properties that name a row on screen, joined by ` / `. |
| `.MatchBy(x => ...)` | Folds a removed and an added row with the same values into one modification (below). |
| `.Label(x => x.Lot.ProductId)`, `.MatchBy(x => new { x.Band.From, x.Order })` | Both also take a value of what the row owns or, as far as it is loaded, points at. |
| `.With(x => new { x.Payment.Reference, x.Payment.PaidOn })` | Values of a record the row points at, written with it when it is added or removed (`payment.reference`), for a record without a history of its own. Only read when it is loaded or new in the same save. |
| `.Ignore(...)`, `IgnoreProperties(...)` | Leaves properties out of one entity, or of all. Owned members by dotted CLR path: `"ShipTo.Notes"`. Applies to adds as well, so a secret is never written. |
| `.FieldName(x => x.Prop, "name")` | Pins a field's name, so renaming the C# property doesn't change what history says. By path for a value inside another: `"Prices[].ZIP"`. |
| `SoftDelete("Deleted")` | A `false → true` change of that flag reads as `Removed`. The flag itself is written only when it goes back. |
| `Root<T>(…, title: x => x.Name)` | What people call the record, reported as `RootTitle`. |
| `.Scope(x => new { x.CompanyId })` | Whom the record belongs to, reported as `Scope` under the names given here. Roots only. |
| `.Link("warehouse", x => x.WarehouseCode)` | Another record the change should also be found from, reported in `Links`. A list gives one link per value; a changed key gives the old and the new. Roots only. |
| `.Link<Warehouse>()` | The same for the root it belongs to, however many foreign keys away (a shelf from its warehouse): a link with that root's name and primary key. |
| `.CreatedByImport()` | The root's creation says how many children it came with (`lineCount: 120`); children are written one by one only when they change later. Roots only. |
| `.Secret(x => x.Password)` | Never written, old or new. The field is named in `AuditChange.Masked`. Members of owned or JSON values by dotted path: `.Secret("Options.Smtp.Password")`, `.Secret("Rows[].Token")`. |
| `SecretKeys(key => …)` | The same for every dictionary and JSON key of the model that the predicate accepts. `.SecretKeys(x => x.Settings, key => …)` gives one dictionary a rule of its own instead: `_ => false` where the keys are codes that only look like a name. |
| `.WhenNone(x => x.Draft, x => x.Published)` | What an empty value stands for: a draft that is empty while nothing differs from the published one. A change from or to empty is written as one from or to that value. |
| `.Summarize(x => x.Body)` | A large value is written as `AuditValueSummary(Bytes, Hash)`. |
| `.Json(x => x.Options)` | An object kept in one column (JSON through a converter, or JSON text) is written member by member: `options.footer.text`. |
| `.Json<Terms>(x => x.TermsJson)`, `.Json<Step>(x => x.StepsJson, "step", s => s.Code)` | The same two for JSON kept as text whose class is known: its members are listed, and can be declared by path (`"TermsJson.PolicyId"`). |
| `.Json(x => x.Prices, "price", p => new { p.Zone, p.Weight })` | A list of objects in one column is compared row by row (below). |
| `.Money(x => x.Fee, x => x.FeeCurrency)`, `.Reference(x => x.AgentId, "agent")`, `.StaffOnly(…)`, `.Derived(…)` | Say something about a field to whoever displays it. They change the vocabulary, not what is captured. |
| `.Kind("date", x => x.InvoiceDate)` | Says what a value is where its type doesn't: a day kept in a `DateTime` (`date`), a time as somebody's clock showed it (`localdatetime`). A screen must convert neither to the reader's time zone. By path for a value inside another: `.Kind("date", "Prices[].ValidFrom")`. |

## Capture

```csharp
public override async Task<int> SaveChangesAsync(CancellationToken ct = default)
{
    ChangeTracker.ApplyAuditValues(user);      // anything that still edits entities runs first
    ChangeTracker.ApplySoftDeletion(user);

    await using var tx = Database.CurrentTransaction == null ? await Database.BeginTransactionAsync(ct) : null;
    var capture = await ChangeTracker.CaptureChangeSetsAsync(Audit, ct);
    await capture.BumpVersionsAsync(ct);       // optional; needs the transaction

    if (capture.KeysAreFinal)                  // HiLo, sequences, client keys: write in the same save
        Write(capture.Complete());
    var saved = await base.SaveChangesAsync(ct);
    if (!capture.KeysAreFinal) { Write(capture.Complete()); await base.SaveChangesAsync(ct); }

    if (tx != null) await tx.CommitAsync(ct);
    return saved;
}
```

Each `AuditChangeSet` has:
- `Id`: a version-7 GUID.
- `CommitId`: shared by every set from one save.
- `CapturedAt`.
- `Root`, `RootId`, `RootKey` and `Version`.
- `Changes`: the root's own change first, then by configuration order.
- `DomainEvents`: the pending events of the root and the changed entities, read before they're dispatched.

Each `AuditChange` has `Entity`, `Key`, `Label`, `Operation` (`Added`, `Modified`, `Removed`) and `Fields`, a map of field name to `AuditFieldChange(Old, New)`. `ReplacedKey` is set when two rows were folded into one.

### What a change contains

- **Modified:** the fields whose values differ, compared with each property's `ValueComparer`. A row whose only changes are ignored properties produces nothing, so audit columns alone never make a change set.
- **Added:** every audited field that isn't null.
- **Removed:** every old value that wasn't null. A soft-deleted child lists them too; a soft-deleted root, which can still be opened, lists what changed with it.
- **Dictionaries** (a `jsonb` `Dictionary<string, string>`, for instance) are diffed per key: `notes.gift: no → yes`.
- **Scalar arrays and lists** are written whole, old and new. No list and an empty one are the same: neither an addition nor a change.
- **Never fields:** primary keys; the foreign key that leads to the root (the change set already says where the row belongs); shadow foreign keys; discriminators; store-generated concurrency tokens such as `xmin`; the root's version.

### Lists of objects in one column

With `.Json(x => x.Prices, "price", keyBy)`, each added, changed or removed row is a change of its own, with the entity name given and the key `keyBy` returns:

- The list may sit inside another JSON value: `x => x.Options.Prices`.
- When the list belongs to an entity under the root, the key starts with that entity's: `{ "break": 9, "zone": "Z1" }`.
- The order of the rows doesn't matter. If a key isn't unique, the list is written whole, old and new.
- Above `limit` changed rows (2,000 by default), one field holds the counts instead: `AuditRowCounts(Added, Modified, Removed)`.

### Rows that move or get replaced

- **A row moved to another root,** or attached and detached by an optional foreign key, is `Removed` (with its old values) from the root it left, and `Added` to the one it joined.
- **A replaced owned value** (assigning a new `Address` instance) is compared with the old one. Only the fields that differ are written, not every column of both.
- **A replaced row with a match key.** Some code replaces child rows instead of updating them, for example value-equal collections synced with `Except`. With `MatchBy`, a removed and an added row of the same entity and match key, in the same change set, become one `Modified` change with only the differing fields. An identical replacement disappears. If the key isn't unique in the set, both rows are reported as they are.

### Parents that aren't loaded

When an audited row's parent isn't tracked (a parcel item updated without its parcel), the capture looks the parent up. It runs one query per parent entity type, inside the current transaction, and only selects the key and foreign-key columns. The root's business key is looked up the same way when the root isn't tracked. Lookups need single-column keys.

### Keys the database generates

Identity keys are temporary until the save. `KeysAreFinal` says whether `Complete()` can run before saving; otherwise call it after, while still inside the transaction.

## Versions

`BumpVersionsAsync()` gives every changed root that has a version column its next value, in one statement per root type, and writes it on each change set. A root inserted by this save starts at 1.

- **It must run inside the transaction that saves the changes;** it refuses otherwise. The rows stay locked until that transaction ends, so two writers to one root get consecutive versions. The second waits for the first to commit.
- **On PostgreSQL the rows are locked in key order** (`WITH locked AS (SELECT … ORDER BY id FOR UPDATE) UPDATE …`), so writers touching the same roots in different orders queue instead of deadlocking.
- **SQLite** uses `UPDATE … RETURNING`. **SQL Server** uses `UPDATE … OUTPUT` (no ordering guarantee). Other providers aren't supported.
- **A tracked root keeps its state.** The new value is set as both current and original, so the save doesn't write it again, and a root that only had child changes stays `Unchanged`.
- **Why a version:** consumers of the change sets (a history view, an index, a projection) can order them, ignore duplicates and late arrivals, and notice a gap. None of that can be added later.

## Writes the tracker doesn't see

`ExecuteUpdate`, raw SQL and bulk imports leave nothing in the change tracker. Record them in the transaction that makes the change:

```csharp
var capture = await context.RecordChangeSetsAsync<Order>(Audit, orderIds, id => new[]
{
    new AuditChange("order", AuditOperation.Modified, new Dictionary<string, AuditFieldChange> { ["status"] = new("open", "closed") }),
});
await capture.BumpVersionsAsync();
Write(capture.Complete());
```

The root's key, title, scope and links are read from the database. A field declared secret is moved to `Masked` here too.

## Vocabulary

`Audit.Describe(context.Model)` lists every field the model can write, one line per root, entity and field:

```
order	order	shipTo.city	string?
order	order	notes.*	string?
order	line	quantity	number
order	parcelItem	serials	list<string>?
```

Whatever `.Money`, `.Reference`, `.StaffOnly` and `.Derived` say follows in a fifth column: `fee  number  currency=feeCurrency`. Secrets have the kind `secret`, summaries `summary`.

Commit it and diff it on pull requests. A removed or renamed field changes what history and change events say. The fix for an accidental rename is `.FieldName(...)`.

`IsLabel` on an entry says that the entity's label is that field alone. With `Reference`, a reader can then show the other record's name in place of an id; `Audit.Find(name)` gives the class and naming properties to look it up by.

## Limits

- **Writes that bypass the change tracker are invisible:** `ExecuteUpdate`/`ExecuteDelete` and raw SQL. Record those with `RecordChangeSetsAsync`.
- **An owned value whose columns are all null loads as null.** If the CLR property has an initializer, EF never tracks the object it left there, so edits to it are neither saved nor audited. Make sure such values have a non-null column, or assign a new instance.
- **No complex types (`ComplexProperty`) and no many-to-many skip navigations yet.**
