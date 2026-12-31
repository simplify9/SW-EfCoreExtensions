using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SW.EfCoreExtensions.UnitTests.Auditing
{
    public class Client
    {
        public string Id { get; set; }
    }

    public class Job
    {
        public string Id { get; set; }
    }

    public class Bill
    {
        public int Id { get; set; }
        public string Status { get; set; }
        /// <summary>By a foreign key with no property of its own.</summary>
        public Bill Replaces { get; set; }
        /// <summary>JSON text of <see cref="BillTerms"/>.</summary>
        public string Terms { get; set; }
        /// <summary>JSON text of a list of <see cref="BillStep"/>.</summary>
        public string Steps { get; set; }
        public List<Fee> Fees { get; set; } = new();
        public List<Settlement> Settlements { get; set; } = new();
    }

    public class BillTerms
    {
        public int? PolicyId { get; set; }
        public DateTime? From { get; set; }
        public BillStep First { get; set; }
    }

    public class BillStep
    {
        public string Code { get; set; }
        public int Days { get; set; }
    }

    /// <summary>Of a job, or of the client when it has none, and on a bill for a while.</summary>
    public class Fee
    {
        public int Id { get; set; }
        public string ClientId { get; set; }
        public string JobId { get; set; }
        public int? BillId { get; set; }
        public decimal Amount { get; set; }
        public bool Deleted { get; set; }
        public Waiver Waiver { get; set; }
    }

    public class Waiver
    {
        public int FeeId { get; set; }
        public string Why { get; set; }
    }

    /// <summary>One receipt may settle several bills.</summary>
    public class Settlement
    {
        public int BillId { get; set; }
        public int ReceiptId { get; set; }
        public Receipt Receipt { get; set; }
        public decimal Amount { get; set; }
    }

    public class Receipt
    {
        public int Id { get; set; }
        public string Reference { get; set; }
    }

    public class BillingDbContext(DbContextOptions<BillingDbContext> options) : DbContext(options)
    {
        public static readonly AuditModel Audit = AuditModel.Configure(a =>
        {
            a.SoftDelete("Deleted");
            a.Root<Client>("client");
            a.Root<Job>("job");
            a.Root<Bill>("bill").UnrecordedWhile(b => b.Status == "Unconfirmed").Json<BillTerms>(b => b.Terms).Json<BillStep>(b => b.Steps, "step", s => s.Code, s => s.Code)
                .Reference("Terms.PolicyId", "policy").Reference("ReplacesId", "bill").Kind("date", "Terms.From");
            a.Entity<Fee>("fee").Label(f => f.ClientId).MatchBy(f => new { f.ClientId, f.JobId }).MemberOf<Bill>(limit: 3).Otherwise<Client>().NamedWhen(f => f.Amount < 0, "refund").Except(f => f.Amount == 999);
            a.Entity<Waiver>("waiver").Within<Job>().Within<Client>().Otherwise<Client>();
            a.Entity<Settlement>("settlement").With(x => new { x.Receipt.Reference });
        });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Fee>(f =>
            {
                f.HasOne<Client>().WithMany().HasForeignKey(x => x.ClientId);
                f.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId);
                f.HasOne<Bill>().WithMany(b => b.Fees).HasForeignKey(x => x.BillId);
                f.HasOne(x => x.Waiver).WithOne().HasForeignKey<Waiver>(w => w.FeeId);
            });
            modelBuilder.Entity<Waiver>().HasKey(w => w.FeeId);
            modelBuilder.Entity<Settlement>(s =>
            {
                s.HasKey(x => new { x.BillId, x.ReceiptId });
                s.HasOne<Bill>().WithMany(b => b.Settlements).HasForeignKey(x => x.BillId);
                s.HasOne(x => x.Receipt).WithMany().HasForeignKey(x => x.ReceiptId);
            });
        }
    }

    [TestClass]
    public class AuditMemberTests
    {
        SqliteConnection connection;

        [TestInitialize]
        public async Task Init()
        {
            connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            await using var db = Db();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new Client { Id = "ACME" }, new Job { Id = "J1" }, new Job { Id = "J2" }, new Bill { Status = "draft" });
            db.AddRange(new Fee { ClientId = "ACME", JobId = "J1", Amount = 10 }, new Fee { ClientId = "ACME", Amount = 5 });
            await db.SaveChangesAsync();
        }

        [TestCleanup]
        public void Cleanup() => connection.Dispose();

        BillingDbContext Db() => new(new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(connection).Options);

        async Task<string[]> Edit(Func<BillingDbContext, Task> edit)
        {
            await using var db = Db();
            await edit(db);
            var capture = await db.ChangeTracker.CaptureChangeSetsAsync(BillingDbContext.Audit);
            await db.SaveChangesAsync();
            return capture.Complete().OrderBy(s => s.Root).ThenBy(s => s.RootId.ToString()).Select(Say).ToArray();
        }

        static string Say(AuditChangeSet set) => $"{set.Root} {set.RootId}: " + string.Join("; ", set.Changes.Select(c =>
            $"{c.Operation} {c.Entity} {string.Join(",", c.Key.Values)} [{string.Join(", ", c.Fields.OrderBy(f => f.Key).Select(f => $"{f.Key} {f.Value.Old}>{f.Value.New}"))}]"));

        static Task<Fee> OfJob(BillingDbContext db) => db.Set<Fee>().SingleAsync(f => f.JobId == "J1");

        [TestMethod]
        public async Task A_bill_sees_a_fee_join_and_leave_and_the_job_sees_which_bill_it_is_on()
        {
            CollectionAssert.AreEqual(new[]
            {
                "bill 1: Added fee 1 [amount >10.0, clientId >ACME, jobId >J1]",
                "job J1: Modified fee 1 [billId >1]",
            }, await Edit(async db => (await OfJob(db)).BillId = 1));

            CollectionAssert.AreEqual(new[] { "job J1: Modified fee 1 [amount 10.0>12]" }, await Edit(async db => (await OfJob(db)).Amount = 12), "its price is the job's affair");

            CollectionAssert.AreEqual(new[]
            {
                "bill 1: Removed fee 1 [amount 12.0>, clientId ACME>, jobId J1>]",
                "job J1: Modified fee 1 [billId 1>]",
            }, await Edit(async db => (await OfJob(db)).BillId = null));
        }

        [TestMethod]
        public async Task A_fee_put_on_a_bill_that_is_new_in_the_same_save_names_it_by_its_real_id()
        {
            CollectionAssert.AreEqual(new[]
            {
                "bill 2: Added bill 2 [status >new]; Added fee 1 [amount >10.0, clientId >ACME, jobId >J1]",
                "job J1: Modified fee 1 [billId >2]",
            }, await Edit(async db => db.Add(new Bill { Status = "new", Fees = { await OfJob(db) } })));
        }

        [TestMethod]
        public async Task More_rows_than_the_limit_are_counted_whether_the_bill_is_loaded_or_not()
        {
            static IEnumerable<Fee> Fees(int count) => Enumerable.Range(0, count).Select(_ => new Fee { ClientId = "ACME", JobId = "J2", BillId = 1, Amount = 1 });

            var three = await Edit(db => Task.Run(() => db.AddRange(Fees(3))));
            Assert.AreEqual(3, three[0].Split("Added fee").Length - 1, "at the limit");

            var four = await Edit(db => Task.Run(() => db.AddRange(Fees(4))));
            Assert.AreEqual("bill 1: Modified bill 1 [feeCount >AuditRowCounts { Added = 4, Modified = 0, Removed = 0 }]", four[0]);
            Assert.AreEqual(4, four[1].Split("Added fee").Length - 1, "the job has them all");

            var gone = await Edit(async db =>
            {
                var bill = await db.Set<Bill>().Include(b => b.Fees).SingleAsync();
                bill.Status = "empty";
                bill.Fees.Clear();
            });
            Assert.AreEqual("bill 1: Modified bill 1 [feeCount >AuditRowCounts { Added = 0, Modified = 0, Removed = 7 }, status draft>empty]", gone[0]);
        }

        [TestMethod]
        public async Task A_fee_marked_as_deleted_and_one_in_its_place_are_compared_by_what_it_was()
        {
            await Edit(async db => (await OfJob(db)).BillId = 1);
            CollectionAssert.AreEqual(new[]
            {
                "bill 1: Removed fee 1 [amount 10.0>, clientId ACME>, jobId J1>]",
                "job J1: Modified fee 3 [amount 10.0>12, billId 1>]",
            }, await Edit(async db =>
            {
                var old = await OfJob(db);
                (old.Deleted, old.BillId, old.Amount) = (true, null, 0);
                db.Add(new Fee { ClientId = "ACME", JobId = "J1", Amount = 12 });
            }));

            // Still on the bill, and gone from it all the same.
            await Edit(async db => (await db.Set<Fee>().SingleAsync(f => f.Id == 3)).BillId = 1);
            CollectionAssert.AreEqual(new[]
            {
                "bill 1: Removed fee 3 [amount 12.0>, clientId ACME>, jobId J1>]",
                "job J1: Removed fee 3 [amount 12.0>, billId 1>, clientId ACME>]",
            }, await Edit(async db => (await db.Set<Fee>().SingleAsync(f => f.Id == 3)).Deleted = true));
        }

        [TestMethod]
        public async Task A_fee_without_a_job_is_in_the_clients_history_until_it_gets_one()
        {
            static Task<Fee> Alone(BillingDbContext db) => db.Set<Fee>().Include(f => f.Waiver).SingleAsync(f => f.Id == 2);

            CollectionAssert.AreEqual(new[] { "client ACME: Modified fee 2 [amount 5.0>6]" }, await Edit(async db => (await Alone(db)).Amount = 6));
            CollectionAssert.AreEqual(new[] { "bill 1: Added fee 2 [amount >6.0, clientId >ACME]", "client ACME: Modified fee 2 [billId >1]" },
                await Edit(async db => (await Alone(db)).BillId = 1), "being on a bill leaves it the client's");
            CollectionAssert.AreEqual(new[] { "client ACME: Added waiver 2 [why >gift]" }, await Edit(async db => (await Alone(db)).Waiver = new Waiver { Why = "gift" }));

            CollectionAssert.AreEqual(new[]
            {
                "client ACME: Removed fee 2 [amount 6.0>, billId 1>]",
                "job J2: Added fee 2 [amount >6.0, billId >1, clientId >ACME]",
            }, await Edit(async db => (await Alone(db)).JobId = "J2"));
            CollectionAssert.AreEqual(new[] { "job J2: Modified waiver 2 [why gift>mistake]" }, await Edit(async db => (await Alone(db)).Waiver.Why = "mistake"));
        }

        [TestMethod]
        public async Task A_foreign_key_without_a_property_is_written_when_it_is_declared() =>
            Assert.AreEqual("bill 2: Added bill 2 [replacesId >1, status >Open]", (await Edit(async db =>
                db.Add(new Bill { Id = 2, Status = "Open", Replaces = await db.Set<Bill>().SingleAsync() }))).Single());

        [TestMethod]
        public async Task A_row_is_called_by_what_it_is()
        {
            var sets = await Edit(async db =>
            {
                (await OfJob(db)).Amount = 9;
                db.Add(new Fee { ClientId = "ACME", JobId = "J1", BillId = 1, Amount = -1 });
            });
            CollectionAssert.AreEqual(new[]
            {
                "bill 1: Added refund 3 [amount >-1, clientId >ACME, jobId >J1]",
                "job J1: Modified fee 1 [amount 10.0>9]; Added refund 3 [amount >-1, billId >1, clientId >ACME]",
            }, sets);

            await using var db = Db();
            Assert.IsTrue(BillingDbContext.Audit.Describe(db.Model).Any(l => l is { Root: "job", Entity: "refund", Field: "amount" }));
            Assert.AreEqual(typeof(Fee), BillingDbContext.Audit.Find("refund").ClrType);
            Assert.ThrowsException<InvalidOperationException>(() => AuditModel.Configure(a => a.Root<Bill>("bill").NamedWhen(_ => true, "other")));
        }

        [TestMethod]
        public async Task Some_rows_are_nobodys_business()
        {
            CollectionAssert.AreEqual(new[] { "job J1: Added fee 4 [amount >2, clientId >ACME]" }, await Edit(db =>
            {
                db.AddRange(new Fee { ClientId = "ACME", JobId = "J1", Amount = 999 }, new Fee { ClientId = "ACME", JobId = "J1", Amount = 2 });
                return Task.CompletedTask;
            }));
            Assert.ThrowsException<InvalidOperationException>(() => AuditModel.Configure(a => a.Root<Bill>("bill").Except(_ => true)));
        }

        [TestMethod]
        public async Task A_row_takes_along_what_its_record_says()
        {
            CollectionAssert.AreEqual(new[] { "bill 1: Added settlement 1,1 [amount >3, receipt.reference >WIRE 7]" },
                await Edit(db => Task.FromResult(db.Add(new Settlement { BillId = 1, Amount = 3, Receipt = new Receipt { Reference = "WIRE 7" } }))));
            CollectionAssert.AreEqual(new[] { "bill 1: Removed settlement 1,1 [amount 3.0>, receipt.reference WIRE 7>]" },
                await Edit(async db => db.Remove(await db.Set<Settlement>().Include(x => x.Receipt).SingleAsync())));
        }

        [TestMethod]
        public async Task A_record_that_may_be_thrown_away_is_recorded_from_when_it_is_confirmed()
        {
            Assert.AreEqual(0, (await Edit(db => { db.Add(new Bill { Id = 9, Status = "Unconfirmed" }); return Task.CompletedTask; })).Length);
            Assert.AreEqual("bill 9: Modified bill 9 [status Unconfirmed>Open]", (await Edit(async db => (await db.Set<Bill>().SingleAsync(b => b.Id == 9)).Status = "Open")).Single());
            Assert.AreEqual("bill 9: Removed bill 9 [status Open>]", (await Edit(async db => db.Remove(await db.Set<Bill>().SingleAsync(b => b.Id == 9)))).Single());

            await Edit(db => { db.Add(new Bill { Id = 9, Status = "Unconfirmed" }); return Task.CompletedTask; });
            Assert.AreEqual(0, (await Edit(async db => db.Remove(await db.Set<Bill>().SingleAsync(b => b.Id == 9)))).Length);
        }

        [TestMethod]
        public async Task Json_kept_as_text_reads_like_the_object_it_is()
        {
            Assert.AreEqual("bill 1: Modified bill 1 [terms.first.days >2, terms.policyId >7]; Added step A [code >A, days >1]; Added step B [code >B, days >2]", (await Edit(async db =>
            {
                var bill = await db.Set<Bill>().SingleAsync();
                bill.Terms = """{"policyId":7,"first":{"days":2}}""";
                bill.Steps = """[{"code":"A","days":1},{"code":"B","days":2}]""";
            })).Single());
            Assert.AreEqual("bill 1: Modified bill 1 [terms.policyId 7>8]; Modified step B [days 2>3]", (await Edit(async db =>
            {
                var bill = await db.Set<Bill>().SingleAsync();
                bill.Terms = """{"first":{"days":2,"code":null},"policyId":8}""";
                bill.Steps = """[{"code":"B","days":3},{"code":"A","days":1}]""";
            })).Single());
        }

        [TestMethod]
        public async Task The_vocabulary_lists_them_and_a_wrong_declaration_is_refused()
        {
            await using var db = Db();
            var lines = BillingDbContext.Audit.Describe(db.Model).Select(l => l.ToString().Replace('\t', ' ')).ToList();
            CollectionAssert.IsSubsetOf(new[] { "bill bill feeCount counts?", "bill fee jobId string?", "bill settlement receipt.reference string?", "client fee billId integer?",
                "bill bill terms.policyId integer? reference=policy", "bill bill terms.from date?", "bill step days integer?", "bill bill replacesId integer? reference=bill" }, lines);
            Assert.IsFalse(lines.Any(l => l.StartsWith("bill waiver") || l.StartsWith("job job feeCount")), "a waiver isn't shown on a bill");

            Task Capture(Action<AuditModelBuilder> more) => db.ChangeTracker.CaptureChangeSetsAsync(AuditModel.Configure(a =>
            {
                a.Root<Bill>("bill");
                more(a);
            }));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Capture(a => a.Entity<Fee>().MemberOf<Client>()), "the client isn't audited here");
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Capture(a => a.Entity<Settlement>().With(x => x.Amount)));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Capture(a => a.Entity<Fee>().With(x => new { x.Waiver.Why, x.ClientId.Length })));
        }
    }
}
