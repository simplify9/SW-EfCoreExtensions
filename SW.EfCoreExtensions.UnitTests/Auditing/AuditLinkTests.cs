using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SW.EfCoreExtensions.UnitTests.Auditing
{
    public class Depot
    {
        public int Id { get; set; }
        public string Code { get; set; }
    }

    public class Hall
    {
        public int Id { get; set; }
        public int DepotId { get; set; }
        public Depot Depot { get; set; }
    }

    /// <summary>With a history of its own, found from its depot too.</summary>
    public class Shelf
    {
        public int Id { get; set; }
        public string Code { get; set; }
        public int HallId { get; set; }
        public Hall Hall { get; set; }
        public List<Tag> Tags { get; set; } = new();
    }

    public class Tag
    {
        public int Id { get; set; }
        public int ShelfId { get; set; }
        public string Text { get; set; }
    }

    public class Lot
    {
        public string Product { get; set; }
        public string Batch { get; set; }
    }

    public class Move
    {
        public int Id { get; set; }
        public List<MoveLine> Lines { get; set; } = new();
    }

    /// <summary>Known by what it owns.</summary>
    public class MoveLine
    {
        public int Id { get; set; }
        public int MoveId { get; set; }
        public Lot Lot { get; set; }
        public int Quantity { get; set; }
    }

    /// <summary>Known by where it is, two records away.</summary>
    public class Find
    {
        public int Id { get; set; }
        public int MoveId { get; set; }
        public Shelf Shelf { get; set; }
        public int ShelfId { get; set; }
        public int Quantity { get; set; }
    }

    public class Rule
    {
        public int Id { get; set; }
        public List<RuleBand> Bands { get; set; } = new();
    }

    public class RuleBand
    {
        public int Id { get; set; }
        public int RuleId { get; set; }
        public int From { get; set; }
        public List<RuleStep> Steps { get; set; } = new();
    }

    /// <summary>Known by the band it is in, and replaced with it.</summary>
    public class RuleStep
    {
        public int Id { get; set; }
        public int BandId { get; set; }
        public RuleBand Band { get; set; }
        public int Order { get; set; }
        public string Place { get; set; }
    }

    public class DepotDbContext(DbContextOptions<DepotDbContext> options) : DbContext(options)
    {
        public static readonly AuditModel Audit = AuditModel.Configure(a =>
        {
            a.Root<Depot>("depot", key: d => d.Code);
            a.Root<Shelf>("shelf", key: s => s.Code).Link<Depot>();
            a.Entity<Tag>("tag");
            a.Root<Move>("move");
            a.Entity<MoveLine>("line").Label(l => l.Lot.Product).MatchBy(l => new { l.Lot.Product, l.Lot.Batch }).Reference("Lot.Product", "product");
            a.Entity<Find>("find").Within<Move>().Label(f => new { Depot = f.Shelf.Hall.DepotId, f.Shelf.Code });
            a.Root<Rule>("rule");
            a.Entity<RuleBand>("band").Label(b => b.From).MatchBy(b => b.From);
            a.Entity<RuleStep>("step").Label(s => new { s.Band.From, s.Order }).MatchBy(s => new { s.Band.From, s.Order });
        });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Hall>();
            modelBuilder.Entity<Shelf>().HasMany(s => s.Tags).WithOne().HasForeignKey(t => t.ShelfId);
            modelBuilder.Entity<Depot>();
            modelBuilder.Entity<Move>().HasMany(m => m.Lines).WithOne().HasForeignKey(l => l.MoveId);
            modelBuilder.Entity<MoveLine>().OwnsOne(l => l.Lot);
            modelBuilder.Entity<Find>().HasOne<Move>().WithMany().HasForeignKey(f => f.MoveId);
            modelBuilder.Entity<Rule>().HasMany(r => r.Bands).WithOne().HasForeignKey(b => b.RuleId);
            modelBuilder.Entity<RuleBand>().HasMany(b => b.Steps).WithOne(s => s.Band).HasForeignKey(s => s.BandId);
        }
    }

    [TestClass]
    public class AuditLinkTests
    {
        SqliteConnection connection;

        [TestInitialize]
        public async Task Init()
        {
            connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            await using var db = Db();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new Depot { Code = "CDG" }, new Depot { Code = "ORY" });
            await db.SaveChangesAsync();
            db.AddRange(new Hall { DepotId = 1 }, new Hall { DepotId = 2 });
            await db.SaveChangesAsync();
            db.Add(new Shelf { Code = "A1", HallId = 1 });
            db.Add(new Move { Lines = { Line("P1", "B1", 1), Line("P1", "B2", 2), Line("P2", null, 3) } });
            db.Add(new Rule { Bands = { Band(1, "floor", "rack"), Band(10, "rack") } });
            await db.SaveChangesAsync();
        }

        [TestCleanup]
        public void Cleanup() => connection.Dispose();

        static MoveLine Line(string product, string batch, int quantity) => new() { Lot = new Lot { Product = product, Batch = batch }, Quantity = quantity };

        static RuleBand Band(int from, params string[] places) =>
            new() { From = from, Steps = places.Select((p, i) => new RuleStep { Order = i + 1, Place = p }).ToList() };

        DepotDbContext Db() => new(new DbContextOptionsBuilder<DepotDbContext>().UseSqlite(connection).Options);

        async Task<IReadOnlyList<AuditChangeSet>> Edit(Func<DepotDbContext, Task> edit)
        {
            await using var db = Db();
            await edit(db);
            var capture = await db.ChangeTracker.CaptureChangeSetsAsync(DepotDbContext.Audit);
            await db.SaveChangesAsync();
            return capture.Complete();
        }

        static string Links(AuditChangeSet set) => string.Join(",", set.Links.Select(l => $"{l.Type} {l.Key}"));

        static string[] Say(AuditChangeSet set) => set.Changes.Select(c =>
            $"{c.Operation} {c.Entity} {c.Label} [{string.Join(", ", c.Fields.OrderBy(f => f.Key).Select(f => $"{f.Key} {f.Value.Old}>{f.Value.New}"))}]").ToArray();

        [TestMethod]
        public async Task A_shelfs_changes_are_found_from_its_depot_whatever_is_loaded()
        {
            Assert.AreEqual("depot 1", Links((await Edit(async db => (await db.Set<Shelf>().SingleAsync()).Code = "A2")).Single()), "nothing else loaded");
            Assert.AreEqual("depot 1", Links((await Edit(async db => (await db.Set<Shelf>().Include(s => s.Hall.Depot).SingleAsync()).Code = "A3")).Single()));
            Assert.AreEqual("depot 1", Links((await Edit(db => { db.Add(new Tag { ShelfId = 1, Text = "cold" }); return Task.CompletedTask; })).Single()), "the shelf isn't loaded");
            Assert.AreEqual("depot 2,depot 1", Links((await Edit(async db => (await db.Set<Shelf>().SingleAsync()).HallId = 2)).Single()), "moved: from both");
            Assert.AreEqual("depot 2", Links((await Edit(async db => db.Remove(await db.Set<Shelf>().SingleAsync()))).Single()));
        }

        [TestMethod]
        public async Task A_shelf_in_a_depot_that_is_new_in_the_same_save_is_linked_by_its_real_id()
        {
            var sets = await Edit(db =>
            {
                db.Add(new Shelf { Code = "N1", Hall = new Hall { Depot = new Depot { Code = "NCE" } } });
                return Task.CompletedTask;
            });
            Assert.AreEqual("depot 3", Links(sets.Single(s => s.Root == "shelf")));
        }

        [TestMethod]
        public async Task A_change_recorded_by_hand_is_linked_too()
        {
            await using var db = Db();
            var capture = await db.RecordChangeSetsAsync<Shelf>(DepotDbContext.Audit, new object[] { 1 },
                _ => new[] { new AuditChange("shelf", AuditOperation.Modified, new Dictionary<string, AuditFieldChange> { ["code"] = new("A1", "B1") }) });
            Assert.AreEqual("depot 1", Links(capture.Complete().Single()));
        }

        [TestMethod]
        public async Task A_line_is_known_by_what_it_owns_also_when_all_lines_are_replaced()
        {
            var set = (await Edit(async db =>
            {
                var move = await db.Set<Move>().Include(m => m.Lines).SingleAsync();
                move.Lines.Clear();
                move.Lines.AddRange([Line("P1", "B1", 1), Line("P1", "B2", 5), Line("P3", "B9", 1)]);
            })).Single();
            CollectionAssert.AreEquivalent(new[]
            {
                "Modified line P1 [quantity 2>5]",
                "Removed line P2 [lot.product P2>, quantity 3>]",
                "Added line P3 [lot.batch >B9, lot.product >P3, quantity >1]",
            }, Say(set), string.Join("\n", Say(set)));
        }

        [TestMethod]
        public async Task A_label_may_come_from_further_away_as_far_as_it_is_loaded()
        {
            async Task<string> LabelOf(Func<IQueryable<Find>, IQueryable<Find>> load) => (await Edit(async db =>
                (await load(db.Set<Find>()).SingleAsync()).Quantity++)).Single().Changes.Single().Label;

            await Edit(db => { db.Add(new Find { MoveId = 1, ShelfId = 1 }); return Task.CompletedTask; });
            Assert.AreEqual("1 / A1", await LabelOf(finds => finds.Include(f => f.Shelf.Hall)));
            Assert.AreEqual("A1", await LabelOf(finds => finds.Include(f => f.Shelf)));
            Assert.IsNull(await LabelOf(finds => finds));
        }

        [TestMethod]
        public async Task A_step_is_known_by_the_band_it_was_replaced_with()
        {
            var set = (await Edit(async db =>
            {
                var rule = await db.Set<Rule>().Include(r => r.Bands).ThenInclude(b => b.Steps).SingleAsync();
                rule.Bands.Clear();
                rule.Bands.AddRange([Band(1, "floor", "shelf"), Band(20, "rack")]);
            })).Single();
            CollectionAssert.AreEquivalent(new[]
            {
                "Removed band 10 [from 10>]", "Added band 20 [from >20]",
                "Modified step 1 / 2 [place rack>shelf]",
                "Removed step 10 / 1 [order 1>, place rack>]", "Added step 20 / 1 [order >1, place >rack]",
            }, Say(set), string.Join("\n", Say(set)));
        }

        [TestMethod]
        public void The_label_is_the_owned_field_and_a_wrong_declaration_is_refused()
        {
            using var db = Db();
            Assert.IsTrue(DepotDbContext.Audit.Describe(db.Model).Single(f => f.Entity == "line" && f.Field == "lot.product").IsLabel);
            Assert.ThrowsException<InvalidOperationException>(() => AuditModel.Configure(a =>
            {
                a.Root<Depot>("depot");
                a.Root<Move>("move").Link<Depot>();
            }).Describe(db.Model), "no foreign key leads there");
        }
    }
}
