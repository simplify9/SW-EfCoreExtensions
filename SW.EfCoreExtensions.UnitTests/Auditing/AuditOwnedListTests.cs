using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SW.EfCoreExtensions.UnitTests.Auditing
{
    public class Tariff
    {
        public string Id { get; set; }
        public decimal Price { get; set; }
    }

    /// <summary>One owned list in a table of its own, that also refers to another root, and one inside the owner's JSON.</summary>
    public class Buyer
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public List<Agreement> Agreements { get; set; } = new();
        public BuyerForm Form { get; set; }
        public BuyerForm OldForm { get; set; }
    }

    public class Agreement
    {
        public string Service { get; set; }
        public string TariffId { get; set; }
        public int Discount { get; set; }
    }

    /// <summary>A row whose key is the two roots it joins.</summary>
    public class Favourite
    {
        public string BuyerId { get; set; }
        public string TariffId { get; set; }
        public int Rank { get; set; }
    }

    public class BuyerForm
    {
        public string Title { get; set; }
        public List<FormField> Fields { get; set; } = new();
    }

    public class FormField
    {
        public string Name { get; set; }
        public bool Required { get; set; }
    }

    public class OwnedListDbContext(DbContextOptions<OwnedListDbContext> options) : DbContext(options)
    {
        public static readonly AuditModel Audit = AuditModel.Configure(a =>
        {
            a.Root<Buyer>("buyer", title: b => b.Name);
            a.Root<Tariff>("tariff");
            a.Entity<Agreement>("agreement").Label(x => x.Service).MatchBy(x => x.Service);
            a.Entity<Favourite>("favourite");
            a.Entity<FormField>("field").Label(f => f.Name).MatchBy(f => f.Name).NamedIn("OldForm.Fields", "oldField");
        });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Tariff>();
            modelBuilder.Entity<Favourite>(f =>
            {
                f.HasKey(x => new { x.BuyerId, x.TariffId });
                f.HasOne<Buyer>().WithMany().HasForeignKey(x => x.BuyerId);
                f.HasOne<Tariff>().WithMany().HasForeignKey(x => x.TariffId);
            });
            modelBuilder.Entity<Buyer>(b =>
            {
                b.OwnsMany(x => x.Agreements, agreement =>
                {
                    agreement.ToTable("agreement");
                    // SQLite generates a key only for a key of one column; the shape with the owner's key in it is set by hand.
                    agreement.Property<int>("Id").ValueGeneratedOnAdd().HasValueGenerator<Counter>();
                    agreement.WithOwner().HasForeignKey("BuyerId");
                    agreement.HasKey("BuyerId", "Id");
                    agreement.HasOne<Tariff>().WithMany().HasForeignKey(x => x.TariffId);
                });
                b.OwnsOne(x => x.Form, form =>
                {
                    form.ToJson();
                    form.OwnsMany(f => f.Fields);
                });
                b.OwnsOne(x => x.OldForm, form =>
                {
                    form.ToJson();
                    form.OwnsMany(f => f.Fields);
                });
            });
        }

        sealed class Counter : Microsoft.EntityFrameworkCore.ValueGeneration.ValueGenerator<int>
        {
            static int last;
            public override bool GeneratesTemporaryValues => false;
            public override int Next(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry) => System.Threading.Interlocked.Increment(ref last);
        }
    }

    [TestClass]
    public class AuditOwnedListTests
    {
        SqliteConnection connection;

        [TestInitialize]
        public async Task Init()
        {
            connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            await using var db = Db();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new Tariff { Id = "T1" }, new Tariff { Id = "T2" });
            db.Add(new Buyer
            {
                Id = "ACME", Name = "Acme", Agreements = { new Agreement { Service = "AIR", TariffId = "T1" }, new Agreement { Service = "SEA", TariffId = "T1", Discount = 3 } },
                Form = new BuyerForm { Title = "Order", Fields = { new FormField { Name = "ref" }, new FormField { Name = "weight" } } },
            });
            await db.SaveChangesAsync();
        }

        [TestCleanup]
        public void Cleanup() => connection.Dispose();

        OwnedListDbContext Db() => new(new DbContextOptionsBuilder<OwnedListDbContext>().UseSqlite(connection).Options);

        async Task<List<AuditChangeSet>> Edit(Action<Buyer> edit)
        {
            await using var db = Db();
            var buyer = await db.Set<Buyer>().SingleAsync();
            edit(buyer);
            var capture = await db.ChangeTracker.CaptureChangeSetsAsync(OwnedListDbContext.Audit);
            Assert.IsTrue(capture.KeysAreFinal, "a position in a JSON list is no key to wait for");
            await db.SaveChangesAsync();
            return capture.Complete().OrderBy(s => s.Root + s.RootId).ToList();
        }

        static string Say(AuditChangeSet set) => $"{set.Root} {set.RootId}: " + string.Join("; ", set.Changes.Select(c =>
            $"{c.Operation} {c.Entity} {c.Label} [{string.Join(", ", c.Fields.OrderBy(f => f.Key).Select(f => $"{f.Key} {f.Value.Old}>{f.Value.New}"))}]"));

        [TestMethod]
        public async Task A_row_of_an_owned_list_is_a_change_of_its_own_in_the_history_of_everything_it_refers_to()
        {
            var sets = await Edit(b => b.Agreements.Add(new Agreement { Service = "RAIL", TariffId = "T2", Discount = 1 }));

            CollectionAssert.AreEqual(new[]
            {
                "buyer ACME: Added agreement RAIL [discount >1, service >RAIL, tariffId >T2]",
                "tariff T2: Added agreement RAIL [buyerId >ACME, discount >1, service >RAIL]",
            }, sets.Select(Say).ToArray());
            CollectionAssert.AreEqual(new[] { "Id" }, sets[0].Changes.Single().Key.Keys.ToArray(), "the owner's key is the root's");
        }

        [TestMethod]
        public async Task An_entity_can_be_kept_to_the_history_of_some_of_the_roots_it_refers_to()
        {
            AuditModel Model(Action<AuditEntityBuilder<Agreement>> within) => AuditModel.Configure(a =>
            {
                a.Root<Buyer>("buyer");
                a.Root<Tariff>("tariff");
                within(a.Entity<Agreement>("agreement").Label(x => x.Service));
            });
            await using var db = Db();
            (await db.Set<Buyer>().SingleAsync()).Agreements.Add(new Agreement { Service = "RAIL", TariffId = "T2", Discount = 1 });

            var sets = (await db.ChangeTracker.CaptureChangeSetsAsync(Model(a => a.Within<Buyer>()))).Complete();
            Assert.AreEqual("buyer ACME: Added agreement RAIL [discount >1, service >RAIL, tariffId >T2]", Say(sets.Single()));

            Assert.ThrowsException<InvalidOperationException>(() => AuditModel.Configure(a => a.Root<Buyer>("buyer").Within<Tariff>()));
            var gone = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => db.ChangeTracker.CaptureChangeSetsAsync(Model(a => a.Within<FormField>())));
            StringAssert.Contains(gone.Message, "(FormField)");
        }

        [TestMethod]
        public async Task A_row_that_joins_two_roots_names_the_other_one_in_the_history_of_each()
        {
            await using var db = Db();
            db.Add(new Favourite { BuyerId = "ACME", TariffId = "T2", Rank = 1 });
            var sets = (await db.ChangeTracker.CaptureChangeSetsAsync(OwnedListDbContext.Audit)).Complete().OrderBy(x => x.Root).ToList();

            CollectionAssert.AreEqual(new[] { "buyer ACME: Added favourite  [rank >1, tariffId >T2]", "tariff T2: Added favourite  [buyerId >ACME, rank >1]" },
                sets.Select(Say).ToArray());
        }

        [TestMethod]
        public async Task A_class_owned_in_two_lists_has_a_name_in_each()
        {
            var sets = await Edit(b =>
            {
                b.Form = new BuyerForm { Title = "Order", Fields = { new FormField { Name = "ref", Required = true } } };
                b.OldForm = new BuyerForm { Title = "Order", Fields = { new FormField { Name = "weight" } } };
            });

            Assert.AreEqual("buyer ACME: Modified buyer  [oldForm.title >Order]; Removed field weight [name weight>, required False>]; " +
                            "Modified field ref [required False>True]; Added oldField weight [name >weight, required >False]", Say(sets.Single()));
            using (var db = Db())
                CollectionAssert.IsSubsetOf(new[] { "buyer\tfield\trequired\tboolean", "buyer\toldField\trequired\tboolean" },
                    OwnedListDbContext.Audit.Describe(db.Model).Select(l => l.ToString()).ToArray());

            await using var other = Db();
            (await other.Set<Buyer>().SingleAsync()).Name = "Acme Ltd";
            var wrong = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => other.ChangeTracker.CaptureChangeSetsAsync(AuditModel.Configure(a =>
            {
                a.Root<Buyer>("buyer");
                a.Entity<FormField>("field").NamedIn("Form.Lines", "line");
            })));
            StringAssert.Contains(wrong.Message, "Form.Lines");
        }

        [TestMethod]
        public async Task Another_tariff_for_the_same_service_is_one_change_for_the_buyer_and_a_move_between_the_tariffs()
        {
            // How an application saves such a list: every row is replaced.
            var sets = await Edit(b => b.Agreements = new List<Agreement>
            {
                new() { Service = "AIR", TariffId = "T2" }, new() { Service = "SEA", TariffId = "T1", Discount = 3 },
            });

            CollectionAssert.AreEqual(new[]
            {
                "buyer ACME: Modified agreement AIR [tariffId T1>T2]",
                "tariff T1: Removed agreement AIR [buyerId ACME>, discount 0>, service AIR>]",
                "tariff T2: Added agreement AIR [buyerId >ACME, discount >0, service >AIR]",
            }, sets.Select(Say).ToArray());
        }

        [TestMethod]
        public async Task A_list_saved_again_without_a_change_is_no_change()
        {
            var sets = await Edit(b =>
            {
                b.Agreements = b.Agreements.Select(a => new Agreement { Service = a.Service, TariffId = a.TariffId, Discount = a.Discount }).ToList();
                b.Form = new BuyerForm { Title = b.Form.Title, Fields = b.Form.Fields.Select(f => new FormField { Name = f.Name, Required = f.Required }).ToList() };
            });
            Assert.AreEqual(0, sets.Count, string.Join("\n", sets.Select(Say)));
        }

        [TestMethod]
        public async Task Two_rows_with_the_same_match_key_saved_again_are_no_change()
        {
            await Edit(b => b.Agreements.Add(new Agreement { Service = "AIR", TariffId = "T2" }));
            var sets = await Edit(b => b.Agreements = b.Agreements.Select(a => new Agreement { Service = a.Service, TariffId = a.TariffId, Discount = a.TariffId == "T2" ? 7 : a.Discount }).ToList());

            CollectionAssert.AreEqual(new[] { "buyer ACME: Modified agreement AIR [discount 0>7]", "tariff T2: Modified agreement AIR [discount 0>7]" }, sets.Select(Say).ToArray());
        }

        [TestMethod]
        public async Task One_buyer_leaving_a_tariff_and_another_joining_it_are_two_changes()
        {
            await using var db = Db();
            db.Add(new Buyer { Id = "BOLT", Name = "Bolt", Form = new BuyerForm(), Agreements = { new Agreement { Service = "AIR", TariffId = "T1" } } });
            var acme = await db.Set<Buyer>().SingleAsync();
            acme.Agreements.Remove(acme.Agreements.Single(a => a.Service == "AIR"));
            var capture = await db.ChangeTracker.CaptureChangeSetsAsync(OwnedListDbContext.Audit);
            await db.SaveChangesAsync();

            var tariff = Say(capture.Complete().Single(s => s.Root == "tariff"));
            StringAssert.Contains(tariff, "Removed agreement AIR [buyerId ACME>");
            StringAssert.Contains(tariff, "Added agreement AIR [buyerId >BOLT");
        }

        [TestMethod]
        public async Task A_list_inside_the_owners_json_is_compared_by_its_match_key_wherever_a_row_stands()
        {
            var sets = await Edit(b => b.Form.Fields = new List<FormField> { new() { Name = "volume" }, new() { Name = "weight", Required = true }, new() { Name = "ref" } });
            CollectionAssert.AreEquivalent(new[] { "Added field volume [name >volume, required >False]", "Modified field weight [required False>True]" },
                Say(sets.Single())["buyer ACME: ".Length..].Split("; "));

            sets = await Edit(b => { b.Form.Title = "Booking"; b.Form.Fields.RemoveAt(0); });
            StringAssert.Contains(Say(sets.Single()), "Modified buyer  [form.title Order>Booking]");
            StringAssert.Contains(Say(sets.Single()), "Removed field volume");
        }

        [TestMethod]
        public void The_vocabulary_lists_it_as_an_entity_without_the_field_that_leads_to_each_root()
        {
            using var db = Db();
            var lines = OwnedListDbContext.Audit.Describe(db.Model).Select(l => l.ToString()).ToList();
            CollectionAssert.IsSubsetOf(new[]
            {
                "buyer\tagreement\ttariffId\tstring?", "buyer\tfield\trequired\tboolean", "buyer\tbuyer\tform.title\tstring?", "tariff\tagreement\tbuyerId\tstring",
            }, lines, string.Join("\n", lines));
            Assert.IsFalse(lines.Any(l => l.Contains("[]") || l.StartsWith("buyer\tagreement\tbuyerId") || l.StartsWith("tariff\tagreement\ttariffId")), string.Join("\n", lines));
        }
    }
}
