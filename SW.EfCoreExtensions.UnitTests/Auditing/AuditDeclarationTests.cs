using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SW.EfCoreExtensions.UnitTests.Auditing
{
    public class PriceList
    {
        public DateTime? ValidFrom { get; set; }
        public DateTime? CallAt { get; set; }
        public DateOnly? Reviewed { get; set; }
        public int Id { get; set; }
        public string Code { get; set; }
        public string Title { get; set; }
        public long Revision { get; set; }
        public int CompanyId { get; set; }
        public string OwnerCode { get; set; }
        public string[] Regions { get; set; } = Array.Empty<string>();
        public string Password { get; set; }
        public string Body { get; set; }
        public decimal Fee { get; set; }
        public string FeeCurrency { get; set; }
        public string Note { get; set; }
        public Dictionary<string, string> Settings { get; set; } = new();
        public Dictionary<string, string> Codes { get; set; } = new();
        public PriceOptions Options { get; set; } = new();
        public string LayoutJson { get; set; }
        [System.ComponentModel.DataAnnotations.Schema.NotMapped] public string Published { get; set; }
        public List<PriceListBreak> Breaks { get; set; } = new();
    }

    /// <summary>One JSON column: an object holding a list of rows, a nested object and a secret.</summary>
    public class PriceOptions
    {
        public List<Price> Prices { get; set; } = new();
        public Footer Footer { get; set; }
        public string ApiKey { get; set; }
        public string[] Tags { get; set; }
    }

    public class Price
    {
        public string Zone { get; set; }
        public decimal Weight { get; set; }
        public decimal Amount { get; set; }
        public string Token { get; set; }
        public string Remark { get; set; }
    }

    public class Footer
    {
        public string Text { get; set; }
        public int Lines { get; set; }
    }

    public class PriceListBreak
    {
        public int Id { get; set; }
        public int PriceListId { get; set; }
        public decimal From { get; set; }
        public List<Price> Prices { get; set; } = new();
    }

    public class DeclarationDbContext(DbContextOptions<DeclarationDbContext> options) : DbContext(options)
    {
        static bool Secret(string key) => key.Contains("password", StringComparison.OrdinalIgnoreCase)
                                          || key.Contains("apikey", StringComparison.OrdinalIgnoreCase);

        public static AuditModel Model(bool import = false) => AuditModel.Configure(a =>
        {
            a.SecretKeys(Secret);
            var root = a.Root<PriceList>("pricelist", key: p => p.Code, version: p => p.Revision, title: p => p.Title)
                .Scope(p => new { p.CompanyId, AccountId = p.OwnerCode })
                .Link("region", p => p.Regions)
                .Secret(p => p.Password)
                .SecretKeys(p => p.Codes, _ => false)
                .Summarize(p => p.Body)
                .Money(p => p.Fee, p => p.FeeCurrency)
                .Reference(p => p.OwnerCode, "customer")
                .StaffOnly(p => p.Note)
                .Derived(p => p.Fee)
                .Kind("date", p => p.ValidFrom).Kind("localdatetime", p => p.CallAt)
                .Json(p => p.Options.Prices, "price", r => new { r.Zone, r.Weight }, r => $"{r.Zone} · {r.Weight}", limit: 3)
                .Secret("Options.Prices[].Token")
                .Json(p => p.LayoutJson, depth: 2);
            if (import) root.CreatedByImport();
            a.Entity<PriceListBreak>("break").Json(b => b.Prices, "breakPrice", r => r.Zone)
                .FieldName("Prices[].Weight", "kilos").Kind("money", "Prices[].Amount");
        });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PriceList>(b =>
            {
                Json(b.Property(p => p.Settings));
                Json(b.Property(p => p.Codes));
                Json(b.Property(p => p.Options));
                Json(b.Property(p => p.Regions));
                b.HasMany(p => p.Breaks).WithOne().HasForeignKey(x => x.PriceListId);
            });
            Json(modelBuilder.Entity<PriceListBreak>().Property(p => p.Prices));
        }

        static string Write<T>(T value) => JsonSerializer.Serialize(value);
        static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json);

        static void Json<T>(PropertyBuilder<T> property) =>
            property.HasConversion(v => Write(v), s => Read<T>(s))
                .Metadata.SetValueComparer(new ValueComparer<T>((a, b) => Write(a) == Write(b), v => Write(v).GetHashCode(), v => Read<T>(Write(v))));
    }

    [TestClass]
    public class AuditDeclarationTests
    {
        SqliteConnection connection;
        AuditModel model;

        [TestInitialize]
        public async Task Init()
        {
            model = DeclarationDbContext.Model();
            connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            await using var db = Db();
            await db.Database.EnsureCreatedAsync();
            db.Add(new PriceList
            {
                Id = 1, Code = "PL-1", Title = "Winter", CompanyId = 7, OwnerCode = "ACME", Regions = new[] { "north" },
                Password = "old-secret", Body = "short", Fee = 5, FeeCurrency = "EUR",
                Settings = new() { ["url"] = "a", ["password"] = "old-secret" },
                LayoutJson = "{\"a\":{\"b\":1},\"c\":[1,2]}",
                Options = new PriceOptions
                {
                    ApiKey = "old-secret", Tags = new[] { "x" }, Footer = new Footer { Text = "hello", Lines = 1 },
                    Prices = { P("Z1", 5, 10), P("Z2", 5, 20) },
                },
                Breaks = { new PriceListBreak { Id = 9, From = 1, Prices = { P("Z1", 1, 1) } } },
            });
            await db.SaveChangesAsync();
        }

        [TestCleanup]
        public void Cleanup() => connection.Dispose();

        static Price P(string zone, decimal weight, decimal amount) => new() { Zone = zone, Weight = weight, Amount = amount };

        DeclarationDbContext Db() => new(new DbContextOptionsBuilder<DeclarationDbContext>().UseSqlite(connection).Options);

        async Task<AuditChangeSet> Edit(Action<PriceList> edit, bool withBreaks = false)
        {
            await using var db = Db();
            var list = withBreaks ? await db.Set<PriceList>().Include(p => p.Breaks).SingleAsync() : await db.Set<PriceList>().SingleAsync();
            edit(list);
            return (await db.ChangeTracker.CaptureChangeSetsAsync(model)).Complete().SingleOrDefault();
        }

        static string Everything(AuditChangeSet set) => JsonSerializer.Serialize(set.Changes.Select(c => new
        {
            c.Label, c.Masked, Key = c.Key?.ToDictionary(k => k.Key, k => $"{k.Value}"), Fields = c.Fields.ToDictionary(f => f.Key, f => $"{f.Value.Old}|{f.Value.New}"),
        }));

        [TestMethod]
        public async Task A_name_is_pinned_inside_a_json_value_too_and_its_members_follow()
        {
            model = AuditModel.Configure(a => a.Root<PriceList>("pricelist").Secret(p => p.Password).Json(p => p.Options)
                .Secret("Options.ApiKey").FieldName("Options.Footer", "foot").FieldName("Options.Footer.Lines", "rows"));

            var set = await Edit(p => p.Options.Footer = new Footer { Text = "bye", Lines = 2 });
            CollectionAssert.AreEquivalent(new[] { "foot.text", "rows" }, set.Changes.Single().Fields.Keys.ToArray());

            await using var db = Db();
            var fields = model.Describe(((DbContext)db).Model).Select(l => l.Field).ToList();
            CollectionAssert.IsSubsetOf(new[] { "foot.text", "rows", "options.tags" }, fields);
            Assert.IsFalse(fields.Any(f => f.StartsWith("options.footer")));
        }

        [TestMethod]
        public async Task A_json_list_reads_row_by_row_with_the_rows_own_keys()
        {
            var set = await Edit(p => p.Options.Prices = new() { P("Z3", 5, 30), P("Z1", 5, 11) }); // Z2 gone, order changed

            Assert.AreEqual(3, set.Changes.Count, "the list itself is not a change of the root's own");
            var modified = set.Changes.Single(c => c.Operation == AuditOperation.Modified);
            Assert.AreEqual(("price", "Z1 · 5"), (modified.Entity, modified.Label));
            CollectionAssert.AreEqual(new[] { "zone", "weight" }, modified.Key.Keys.ToArray());
            CollectionAssert.AreEqual(new[] { "amount" }, modified.Fields.Keys.ToArray());
            Assert.AreEqual(new AuditFieldChange(10m, 11m), modified.Fields["amount"]);
            Assert.AreEqual(30m, set.Changes.Single(c => c.Operation == AuditOperation.Added).Fields["amount"].New);
            Assert.AreEqual("Z2", set.Changes.Single(c => c.Operation == AuditOperation.Removed).Fields["zone"].Old);
        }

        [TestMethod]
        public async Task An_empty_text_and_none_are_the_same_in_a_row()
        {
            var set = await Edit(p => p.Options.Prices = p.Options.Prices.Select(x => new Price { Zone = x.Zone, Weight = x.Weight, Amount = x.Amount + 1, Token = x.Token, Remark = "" }).ToList());
            foreach (var change in set.Changes) CollectionAssert.AreEqual(new[] { "amount" }, change.Fields.Keys.ToArray());
        }

        [TestMethod]
        public async Task A_rows_field_can_be_pinned_and_typed_by_its_path()
        {
            await using var db = Db();
            var lines = model.Describe(((DbContext)db).Model).Select(l => l.ToString()).ToList();
            CollectionAssert.IsSubsetOf(new[] { "pricelist\tbreakPrice\tkilos\tnumber?", "pricelist\tbreakPrice\tamount\tmoney?" }, lines, string.Join("\n", lines));

            var row = (await Edit(p => p.Breaks[0].Prices.ForEach(x => x.Weight++), withBreaks: true)).Changes.First(c => c.Entity == "breakPrice");
            CollectionAssert.AreEqual(new[] { "kilos" }, row.Fields.Keys.ToArray());
        }

        [TestMethod]
        public async Task A_row_under_a_child_carries_the_childs_key()
        {
            var set = await Edit(p => p.Breaks[0].Prices[0].Amount = 2, withBreaks: true);
            var row = set.Changes.Single();
            Assert.AreEqual("breakPrice", row.Entity);
            Assert.AreEqual((9, "Z1"), (row.Key["break"], row.Key["key"]));
        }

        [TestMethod]
        public async Task Rows_without_a_unique_key_are_written_as_whole_lists_and_too_many_as_counts()
        {
            var same = await Edit(p => p.Options.Prices = new() { P("Z1", 5, 1), P("Z1", 5, 2) });
            Assert.AreEqual("options.prices", same.Changes.Single().Fields.Keys.Single());

            var many = await Edit(p => p.Options.Prices = new() { P("A", 1, 1), P("B", 1, 1), P("Z1", 5, 99) });
            Assert.AreEqual(new AuditRowCounts(2, 1, 1), many.Changes.Single().Fields["options.prices"].New);
        }

        [TestMethod]
        public async Task An_object_in_one_column_is_compared_by_path_and_json_text_too()
        {
            var set = await Edit(p =>
            {
                p.Options.Footer.Text = "bye";
                p.Options.Tags = new[] { "x", "y" };
                p.LayoutJson = "{\"a\":{\"b\":2},\"c\":[1,2]}";
            });
            var fields = set.Changes.Single().Fields;
            CollectionAssert.AreEquivalent(new[] { "options.footer.text", "options.tags", "layoutJson.a.b" }, fields.Keys.ToArray());
            Assert.AreEqual(new AuditFieldChange("hello", "bye"), fields["options.footer.text"]);
            Assert.AreEqual(2L, fields["layoutJson.a.b"].New);
        }

        [TestMethod]
        public async Task Secrets_are_named_and_never_written_wherever_they_are()
        {
            var set = await Edit(p =>
            {
                p.Password = "new-secret";
                p.Settings["password"] = "new-secret";
                p.Settings["url"] = "b";
                p.Options.ApiKey = "new-secret";
                p.Options.Prices[0].Token = "new-secret";
            });
            var own = set.Changes.Single(c => c.Entity == "pricelist");
            CollectionAssert.AreEqual(new[] { "options.ApiKey", "password", "settings.password" }.Select(n => n.Replace("ApiKey", "apiKey")).ToArray(), own.Masked.ToArray());
            CollectionAssert.AreEqual(new[] { "settings.url" }, own.Fields.Keys.ToArray());
            CollectionAssert.AreEqual(new[] { "token" }, set.Changes.Single(c => c.Entity == "price").Masked.ToArray());
            Assert.IsFalse(Everything(set).Contains("secret"), Everything(set));

            var only = await Edit(p => p.Password = "new-secret");
            Assert.AreEqual("password", only.Changes.Single().Masked.Single(), "a change of nothing but a secret is still a change");
        }

        [TestMethod]
        public async Task A_dictionary_of_codes_has_a_rule_of_its_own()
        {
            var set = await Edit(p => { p.Codes["password"] = "P1"; p.Settings["password"] = "new-secret"; });
            Assert.AreEqual(new AuditFieldChange(null, "P1"), set.Changes.Single().Fields["codes.password"]);
            CollectionAssert.AreEqual(new[] { "settings.password" }, set.Changes.Single().Masked.ToArray());

            await using var db = Db();
            var id = await db.Set<PriceList>().Select(p => p.Id).SingleAsync();
            var capture = await db.RecordChangeSetsAsync<PriceList>(model, [id], _ =>
                [new AuditChange("pricelist", AuditOperation.Modified, new Dictionary<string, AuditFieldChange> { ["codes.password"] = new(null, "P2"), ["settings.password"] = new(null, "new-secret") })]);
            var change = capture.Complete().Single().Changes.Single();
            CollectionAssert.AreEqual(new[] { "codes.password" }, change.Fields.Keys.ToArray());
            CollectionAssert.AreEqual(new[] { "settings.password" }, change.Masked.ToArray());
        }

        [TestMethod]
        public async Task Secrets_stay_out_of_creations_and_removals()
        {
            await using var db = Db();
            db.Remove(await db.Set<PriceList>().Include(p => p.Breaks).SingleAsync());
            db.Add(new PriceList { Id = 2, Code = "PL-2", Password = "new-secret", Settings = new() { ["password"] = "new-secret" }, Options = new() { ApiKey = "new-secret" } });
            var sets = (await db.ChangeTracker.CaptureChangeSetsAsync(model)).Complete();
            Assert.AreEqual(2, sets.Count);
            foreach (var set in sets)
            {
                Assert.IsFalse(Everything(set).Contains("secret"), Everything(set));
                CollectionAssert.IsSubsetOf(new[] { "password", "settings.password", "options.apiKey" }, set.Changes[0].Masked.ToArray());
            }
        }

        [TestMethod]
        public async Task A_large_value_is_its_size_and_hash()
        {
            var set = await Edit(p => p.Body = new string('x', 5000));
            var change = set.Changes.Single().Fields["body"];
            Assert.AreEqual((5L, 5000L), (((AuditValueSummary)change.Old).Bytes, ((AuditValueSummary)change.New).Bytes));
            Assert.AreNotEqual(((AuditValueSummary)change.Old).Hash, ((AuditValueSummary)change.New).Hash);
        }

        [TestMethod]
        public async Task The_root_says_its_title_whom_it_belongs_to_and_what_it_is_found_from()
        {
            void Described(AuditChangeSet set, params string[] links)
            {
                Assert.AreEqual(("PL-1", "Winter"), (set.RootKey, set.RootTitle));
                Assert.AreEqual((7, "ACME"), (set.Scope["companyId"], set.Scope["accountId"]));
                CollectionAssert.AreEquivalent(links, set.Links.Select(l => $"{l.Type} {l.Key}").ToArray());
            }

            Described(await Edit(p => p.Regions = new[] { "south" }), "region south", "region north");

            await using var db = Db(); // the root isn't loaded: read with one query
            (await db.Set<PriceListBreak>().SingleAsync()).From = 3;
            Described((await db.ChangeTracker.CaptureChangeSetsAsync(model)).Complete().Single(), "region north");
        }

        [TestMethod]
        public async Task An_imported_root_counts_its_children_and_writes_them_when_they_change()
        {
            model = DeclarationDbContext.Model(import: true);
            await using (var db = Db())
            {
                db.Add(new PriceList { Id = 3, Code = "PL-3", Breaks = { new PriceListBreak { Id = 1 }, new PriceListBreak { Id = 2 } } });
                var created = (await db.ChangeTracker.CaptureChangeSetsAsync(model)).Complete().Single();
                Assert.AreEqual(2, created.Changes.Single().Fields["breakCount"].New);
            }
            var edited = await Edit(p => p.Breaks[0].From = 5, withBreaks: true);
            Assert.AreEqual("break", edited.Changes.Single().Entity);
        }

        [TestMethod]
        public async Task An_empty_value_can_stand_for_another_one()
        {
            var draft = AuditModel.Configure(a => a.Root<PriceList>("pricelist").Ignore(p => new { p.Title, p.Note })
                .Json(p => p.LayoutJson).FieldName(p => p.LayoutJson, "layout").WhenNone(p => p.LayoutJson, p => p.Published));
            async Task<string> Change(string from, string to, string published)
            {
                await using var db = Db();
                var list = await db.Set<PriceList>().SingleAsync();
                list.LayoutJson = from;
                await db.SaveChangesAsync();
                (list.LayoutJson, list.Published) = (to, published);
                var sets = (await db.ChangeTracker.CaptureChangeSetsAsync(draft)).Complete();
                return sets.Count == 0 ? "nothing" : string.Join(", ", sets.Single().Changes.Single().Fields.Select(f => $"{f.Key} {f.Value.Old}>{f.Value.New}"));
            }
            const string live = "{\"columns\":3,\"font\":\"A\"}", edited = "{\"columns\":4,\"font\":\"A\"}";

            Assert.AreEqual("layout.columns 3>4", await Change(null, edited, live), "a first draft");
            Assert.AreEqual("layout.columns 4>3", await Change(edited, null, live), "taken back");
            Assert.AreEqual("nothing", await Change(edited, null, edited), "published as it is");
            Assert.AreEqual("layout.columns 4>, layout.font A>", await Change(edited, null, null), "not said");
        }

        [TestMethod]
        public async Task A_bulk_write_is_recorded_with_versions_and_without_secrets()
        {
            await using var db = Db();
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Set<PriceList>().ExecuteUpdateAsync(s => s.SetProperty(p => p.Fee, 6));
            var capture = await db.RecordChangeSetsAsync<PriceList>(model, new object[] { 1L }, _ => new[]
            {
                new AuditChange("pricelist", AuditOperation.Modified, new Dictionary<string, AuditFieldChange>
                {
                    ["fee"] = new(5m, 6m), ["password"] = new("old-secret", "new-secret"),
                }, masked: new[] { "keptElsewhere" }),
            });
            await capture.BumpVersionsAsync();
            var set = capture.Complete().Single();
            await tx.CommitAsync();

            Assert.AreEqual((1, "PL-1", 1L), (set.RootId, set.RootKey, set.Version));
            CollectionAssert.AreEqual(new[] { "fee" }, set.Changes.Single().Fields.Keys.ToArray());
            CollectionAssert.AreEqual(new[] { "keptElsewhere", "password" }, set.Changes.Single().Masked.ToArray());
        }

        [TestMethod]
        public void The_vocabulary_says_what_was_declared()
        {
            using var db = Db();
            var lines = model.Describe(((DbContext)db).Model).Select(l => l.ToString()).ToList();
            foreach (var expected in new[]
                     {
                         "pricelist\tpricelist\tpassword\tsecret?",
                         "pricelist\tpricelist\tbody\tsummary?",
                         "pricelist\tpricelist\tfee\tnumber\tcurrency=feeCurrency derived",
                         "pricelist\tpricelist\tvalidFrom\tdate?", "pricelist\tpricelist\tcallAt\tlocaldatetime?", "pricelist\tpricelist\treviewed\tdate?",
                         "pricelist\tpricelist\townerCode\tstring?\treference=customer",
                         "pricelist\tpricelist\tnote\tstring?\tstaffOnly",
                         "pricelist\tpricelist\toptions.footer.lines\tinteger?",
                         "pricelist\tpricelist\toptions.apiKey\tsecret?",
                         "pricelist\tprice\tamount\tnumber?",
                         "pricelist\tprice\ttoken\tsecret?",
                         "pricelist\tbreakPrice\tzone\tstring?",
                         "pricelist\tpricelist\tlayoutJson.*\tobject?",
                         "pricelist\tpricelist\tsettings.*\tstring?",
                     })
                CollectionAssert.Contains(lines, expected, string.Join("\n", lines));
            CollectionAssert.AreEqual(new[] { "pricelist" }, model.Roots.ToArray());
        }
    }
}
