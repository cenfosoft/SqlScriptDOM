using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdversarialReview.Tests;

[TestClass]
public sealed class SpendLedgerTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private string path = null!;
    private Clock clock = null!;
    private SqliteReviewSpendLedger Ledger => new(path, clock);
    private static readonly CancellationToken Token = CancellationToken.None;

    [TestInitialize]
    public void Initialize()
    {
        // A unique exact path per test, outside OS temporary directories; no shared DB or wildcard deletion.
        path = Path.GetFullPath($".review-spend-{Guid.NewGuid():N}.db");
        clock = new(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
            File.Delete(path + suffix);
    }

    private static CycleClaim Claim(string authorization = "label-event-1", int pr = 1,
        decimal maximum = 1m, decimal monthly = 2m, string repository = "owner/repo", int rounds = 3,
        string actor = "allancascante", string label = "adversarial-review:run") =>
        new(repository, pr, FoundationTests.Sha, authorization, maximum, monthly, rounds, actor, label);

    private static ReviewRound Round(int number = 1, decimal? cost = 0.1m, string outcome = "completed") =>
        new(number, "github-models", "first", "First eligible configured model.", "1.0",
            cost.HasValue ? 10 : null, cost.HasValue ? 5 : null, 100, cost, outcome);

    private async Task<object?> ReadAsync(string sql)
    {
        using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        await connection.OpenAsync();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    [TestMethod]
    public async Task ReopenRetainsFullReservationAndReplayAcrossPrShaAndMonth()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(cost: 0m), Token);
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        foreach (CycleClaim replay in new[]
        {
            claim, claim with { PullRequest = 99 }, claim with { HeadSha = FoundationTests.OtherSha },
            claim with { Repository = "OWNER/REPO" }
        })
            await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(replay, Token));
        clock.Now = clock.Now.AddMonths(1);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(claim, Token));
        Assert.AreEqual(1L, await ReadAsync("SELECT count(*) FROM claims;"));
    }

    [TestMethod]
    public async Task ConcurrentClaimsAcrossPrsCannotExceedRepositoryMonthlyLimit()
    {
        Task<bool>[] tasks = Enumerable.Range(1, 12).Select(index => Task.Run(async () =>
        {
            try
            {
                await Ledger.ClaimAsync(Claim($"event-{index}", index), Token);
                return true;
            }
            catch (ContractException)
            {
                return false;
            }
        })).ToArray();
        bool[] admitted = await Task.WhenAll(tasks);
        Assert.AreEqual(2, admitted.Count(value => value));
        Assert.AreEqual(2_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        await Ledger.ClaimAsync(Claim(repository: "other/repo"), Token);
        Assert.AreEqual(3L, await ReadAsync("SELECT count(*) FROM claims;"));
    }

    [TestMethod]
    public async Task ConcurrentSameAuthorizationAdmitsExactlyOnce()
    {
        Task<int>[] tasks = Enumerable.Range(1, 8).Select(index => Task.Run(async () =>
        {
            try
            {
                await Ledger.ClaimAsync(Claim(pr: index, monthly: 20), Token);
                return 1;
            }
            catch (ContractException)
            {
                return 0;
            }
        })).ToArray();
        Assert.AreEqual(1, (await Task.WhenAll(tasks)).Sum());
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task LowerLimitIsStickyEvenWhenExistingReservationsExceedIt()
    {
        await Ledger.ClaimAsync(Claim(maximum: 2, monthly: 4), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.ClaimAsync(Claim("lower", maximum: 0.1m, monthly: 1), Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.ClaimAsync(Claim("raise", maximum: 1, monthly: 10), Token));
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT limit_micro_usd FROM monthly_budgets;"));
        Assert.AreEqual(2_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task RecordsRequireMatchingImmutableClaim()
    {
        CycleClaim claim = Claim();
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(), Token));
        await Ledger.ClaimAsync(claim, Token);
        foreach (CycleClaim altered in new[]
        {
            claim with { Repository = "other/repo" }, claim with { PullRequest = 2 },
            claim with { HeadSha = FoundationTests.OtherSha }, claim with { AuthorizationId = "other" },
            claim with { MaximumCostUsd = 0.5m }, claim with { MonthlyLimitUsd = 3 },
            claim with { MaximumRounds = 2 }, claim with { AuthorizedActor = "other-actor" },
            claim with { AuthorizationLabel = "other-label" }
        })
            await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(altered, Round(), Token));
        Assert.AreEqual(0L, await ReadAsync("SELECT count(*) FROM rounds;"));
    }

    [TestMethod]
    public async Task OrderedRecordsAreIdempotentButConflictingDuplicatesAreRejected()
    {
        CycleClaim claim = Claim(rounds: 2);
        await Ledger.ClaimAsync(claim, Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(2), Token));
        await Ledger.RecordAsync(claim, Round(), Token);
        await Ledger.RecordAsync(claim, Round(cost: 0.100000m), Token);
        foreach (ReviewRound conflict in new[]
        {
            Round(cost: 0.2m), Round() with { Model = "second" },
            Round() with { SelectionReason = "Different selection." }, Round() with { InputTokens = 11 },
            Round() with { PromptVersion = "2.0" }, Round() with { LatencyMilliseconds = 101 },
            Round(outcome: "malformed")
        })
            await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, conflict, Token));
        await Ledger.RecordAsync(claim, Round(2), Token);
        await Ledger.RecordAsync(claim, Round(2), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(3), Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(claim, Token));
        Assert.AreEqual(2L, await ReadAsync("SELECT count(*) FROM rounds;"));
    }

    [TestMethod]
    public async Task UnknownBillingStaysNullAndStopsFurtherRoundsWithoutReleasingReservation()
    {
        CycleClaim claim = Claim(monthly: 1);
        ReviewRound unknown = Round(cost: null, outcome: "failed");
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, unknown, Token);
        await Ledger.RecordAsync(claim, unknown, Token);
        Assert.AreEqual(DBNull.Value, await ReadAsync("SELECT cost_micro_usd FROM rounds;"));
        Assert.AreEqual(DBNull.Value, await ReadAsync("SELECT input_tokens FROM rounds;"));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(2), Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(claim, Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(Claim("another", monthly: 1), Token));
    }

    [DataTestMethod]
    [DataRow("failed")]
    [DataRow("malformed")]
    [DataRow("cancelled")]
    [DataRow("budget-exceeded")]
    public async Task TerminalRoundStopsCycleEvenWithKnownZeroCost(string outcome)
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(cost: 0, outcome: outcome), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(2), Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(claim, Token));
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task RejectsOverspendingAndPreservesValidPriorRecords()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(cost: 0.7m), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(2, 0.300001m), Token));
        await Ledger.RecordAsync(claim, Round(2, 0.3m), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(3, 0m), Token));
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT sum(cost_micro_usd) FROM rounds;"));
    }

    [TestMethod]
    public async Task StrictUsageAndRoundValidationRejectsInvalidMetadata()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        foreach (ReviewRound invalid in new[]
        {
            Round(0), Round(4), Round(cost: -1), Round(cost: 0.0000001m),
            Round(cost: decimal.MaxValue), Round() with { InputTokens = -1 },
            Round() with { OutputTokens = -1 }, Round() with { InputTokens = null },
            Round() with { InputTokens = null, OutputTokens = null },
            Round(cost: null), Round(cost: null, outcome: "budget-exceeded"),
            Round() with { LatencyMilliseconds = -1 },
            Round() with { Outcome = "unknown" }, Round() with { Model = "" },
            Round() with { PromptVersion = null! }, Round() with { SelectionReason = "" }
        })
            await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, invalid, Token));
        await Ledger.RecordAsync(claim, Round(), Token);
        Assert.AreEqual(1L, await ReadAsync("SELECT count(*) FROM rounds;"));
    }

    [TestMethod]
    public async Task ValidatesBudgetPrecisionOverflowAndIdentitiesBeforeOpeningStore()
    {
        foreach (CycleClaim invalid in new[]
        {
            Claim(maximum: 0), Claim(maximum: -1), Claim(monthly: 0), Claim(maximum: 3, monthly: 2),
            Claim(maximum: 0.0000001m), Claim(monthly: 2.0000001m),
            Claim(maximum: decimal.MaxValue, monthly: decimal.MaxValue), Claim(monthly: 9223372036854.775808m),
            Claim(rounds: 0), Claim(rounds: 4), Claim(rounds: 101), Claim(pr: 0), Claim(repository: "owner"),
            Claim(repository: "../repo"), Claim(repository: "owner/repo/extra"), Claim(repository: "o/r\n"),
            Claim(repository: "o/r?"), Claim(authorization: ""), Claim() with { HeadSha = "invalid" },
            Claim() with { HeadSha = FoundationTests.Sha.ToUpperInvariant() }, Claim(actor: "not valid"),
            Claim(label: "")
        })
            await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(invalid, Token));
        Assert.IsFalse(File.Exists(path));
        Assert.ThrowsException<ArgumentException>(() => new SqliteReviewSpendLedger(":memory:"));
        Assert.ThrowsException<ArgumentException>(() => new SqliteReviewSpendLedger("relative.db"));
        await Ledger.ClaimAsync(Claim(maximum: 0.000001m, monthly: 0.000001m), Token);
        Assert.AreEqual(1L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task MaximumIntegerMicroUsdBudgetIsExactAndCannotOverflowOnAdmission()
    {
        decimal maximum = 9223372036854.775807m;
        await Ledger.ClaimAsync(Claim(maximum: maximum, monthly: maximum), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.ClaimAsync(Claim("more", maximum: 0.000001m, monthly: maximum), Token));
        Assert.AreEqual(long.MaxValue, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task UtcMonthBoundaryExpiresAdmissionButAllowsLateSettlement()
    {
        clock.Now = new DateTimeOffset(2026, 2, 1, 1, 59, 59, TimeSpan.FromHours(2));
        CycleClaim first = Claim(monthly: 1);
        await Ledger.ClaimAsync(first, Token);
        await Ledger.EnsureActiveAsync(first, Token);
        Assert.AreEqual("2026-01", await ReadAsync("SELECT month FROM claims;"));
        clock.Now = clock.Now.AddSeconds(1);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(first, Token));
        await Ledger.RecordAsync(first, Round(), Token);
        CycleClaim next = Claim("february", monthly: 1);
        await Ledger.ClaimAsync(next, Token);
        await Ledger.EnsureActiveAsync(next, Token);
        Assert.AreEqual(2L, await ReadAsync("SELECT count(*) FROM monthly_budgets;"));
        Assert.AreEqual(2_000_000L, await ReadAsync("SELECT sum(reserved_micro_usd) FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task UnsupportedSchemaAndCorruptStoreFailClosedWithoutReset()
    {
        await Ledger.ClaimAsync(Claim(), Token);
        await ReadAsync("PRAGMA user_version = 99;");
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(Claim("next"), Token));
        Assert.AreEqual(1L, await ReadAsync("SELECT count(*) FROM claims;"));
        File.Delete(path);
        await File.WriteAllTextAsync(path, "not a SQLite database");
        await Assert.ThrowsExceptionAsync<SqliteException>(() => Ledger.ClaimAsync(Claim(), Token));
        Assert.AreEqual("not a SQLite database", await File.ReadAllTextAsync(path));
    }

    [TestMethod]
    public async Task VersionThreeMigrationPreservesUsageAndAcceptsIdempotentOverrunSettlement()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(), Token);
        await ReadAsync("""
            ALTER TABLE rounds RENAME TO rounds_v4;
            CREATE TABLE rounds(
                repository TEXT NOT NULL, authorization_id TEXT NOT NULL,
                number INTEGER NOT NULL CHECK(number BETWEEN 1 AND 3), fingerprint TEXT NOT NULL,
                input_tokens INTEGER CHECK(input_tokens >= 0), output_tokens INTEGER CHECK(output_tokens >= 0),
                latency_ms INTEGER NOT NULL CHECK(latency_ms >= 0),
                cost_micro_usd INTEGER CHECK(cost_micro_usd >= 0),
                outcome TEXT NOT NULL CHECK(outcome IN ('completed', 'malformed', 'failed', 'cancelled')),
                provider TEXT NOT NULL, model TEXT NOT NULL, selection_reason TEXT NOT NULL, prompt_version TEXT NOT NULL,
                PRIMARY KEY(repository, authorization_id, number),
                FOREIGN KEY(repository, authorization_id) REFERENCES claims(repository, authorization_id)
            ) STRICT;
            INSERT INTO rounds SELECT * FROM rounds_v4;
            DROP TABLE rounds_v4;
            ALTER TABLE claims DROP COLUMN settlement_eligible;
            ALTER TABLE claims DROP COLUMN request_pending;
            ALTER TABLE claims DROP COLUMN released_micro_usd;
            PRAGMA user_version = 3;
            """);

        ReviewRound[] history = await Ledger.ReadHistoryAsync(
            "owner/repo", 1, FoundationTests.Sha, Token, claim.AuthorizationId);
        Assert.AreEqual(5L, await ReadAsync("PRAGMA user_version;"));
        Assert.AreEqual(1, history.Length);
        Assert.AreEqual(0.1m, history[0].EstimatedCostUsd);

        ReviewRound overrun = Round(2, 1.1m, "budget-exceeded");
        await Ledger.RecordAsync(claim, overrun, Token);
        await Ledger.RecordAsync(claim, overrun, Token);

        Assert.AreEqual(2L, await ReadAsync("SELECT count(*) FROM rounds;"));
        Assert.AreEqual(1_200_000L, await ReadAsync("SELECT sum(cost_micro_usd) FROM rounds;"));
        Assert.AreEqual(1_200_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.ClaimAsync(Claim("another", maximum: 0.9m), Token));
    }

    [TestMethod]
    public async Task ExistingUnversionedDatabaseIsNotAdoptedOrReset()
    {
        using (SqliteConnection connection = new($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated(value INTEGER);";
            await command.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(Claim(), Token));
        Assert.AreEqual(0L, await ReadAsync("PRAGMA user_version;"));
        Assert.AreEqual(1L, await ReadAsync("SELECT count(*) FROM sqlite_master WHERE name = 'unrelated';"));
    }

    [TestMethod]
    public async Task LockedStoreReportsSqliteFailureAndNeverAdmitsUnreservedClaim()
    {
        await Ledger.ClaimAsync(Claim(), Token);
        using SqliteConnection connection = new($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        SqliteException error = await Assert.ThrowsExceptionAsync<SqliteException>(() => Task.Run(() =>
            Ledger.ClaimAsync(Claim("locked"), Token)));
        Assert.AreEqual(5, error.SqliteErrorCode);
        transaction.Rollback();
        Assert.AreEqual(1L, await ReadAsync("SELECT count(*) FROM claims;"));
    }

    [TestMethod]
    public async Task RecordsPersistOnlyUsageAndFingerprintsNotFreeformPromptOrResponseText()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round() with { SelectionReason = "sensitive-freeform-sentinel" }, Token);
        byte[] content = await File.ReadAllBytesAsync(path);
        Assert.IsFalse(System.Text.Encoding.UTF8.GetString(content).Contains("sensitive-freeform-sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AuthorizationRoundBudgetShaAndFinalStatusArePersisted()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(), Token);
        await Ledger.RecordFinalStatusAsync(claim, "human-review-required", Token);
        await Ledger.RecordFinalStatusAsync(claim, "human-review-required", Token);

        Assert.AreEqual("allancascante", await ReadAsync("SELECT authorized_actor FROM claims;"));
        Assert.AreEqual("adversarial-review:run", await ReadAsync("SELECT authorization_label FROM claims;"));
        Assert.AreEqual(FoundationTests.Sha, await ReadAsync("SELECT head_sha FROM claims;"));
        Assert.AreEqual("human-review-required", await ReadAsync("SELECT final_status FROM claims;"));
        Assert.AreEqual(100_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        Assert.AreEqual("completed", await ReadAsync("SELECT outcome FROM rounds;"));
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.RecordFinalStatusAsync(claim, "complete", Token));
    }

    [TestMethod]
    public async Task VersionOneMigrationPreservesReservationsAndRejectsUnrecoverableLegacyHistory()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(), Token);
        await ReadAsync("""
            ALTER TABLE rounds DROP COLUMN provider;
            ALTER TABLE rounds DROP COLUMN model;
            ALTER TABLE rounds DROP COLUMN selection_reason;
            ALTER TABLE rounds DROP COLUMN prompt_version;
            ALTER TABLE claims DROP COLUMN final_status;
            ALTER TABLE claims DROP COLUMN authorization_label;
            ALTER TABLE claims DROP COLUMN authorized_actor;
            ALTER TABLE claims DROP COLUMN settlement_eligible;
            ALTER TABLE claims DROP COLUMN request_pending;
            ALTER TABLE claims DROP COLUMN released_micro_usd;
            PRAGMA user_version = 1;
            """);
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.ReadHistoryAsync("owner/repo", 1, FoundationTests.Sha, Token));
        // Failed history reads roll back migration; a normal ledger operation can migrate without erasing data.
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(claim, Token));
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        Assert.AreEqual(1L, await ReadAsync("SELECT count(*) FROM rounds;"));
        await Ledger.EnsureActiveAsync(claim, Token);
        Assert.AreEqual(5L, await ReadAsync("PRAGMA user_version;"));
    }

    [DataTestMethod]
    [DataRow("complete", "completed")]
    [DataRow("human-review-required", "malformed")]
    [DataRow("incomplete", "failed")]
    [DataRow("stale", "cancelled")]
    public async Task ClosureReleasesOnlyUnusedFundsAndPreventsReplay(string status, string outcome)
    {
        CycleClaim claim = Claim(monthly: 1);
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.EnsureActiveAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(cost: 0.159445m, outcome: outcome), Token);
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            Ledger.RecordFinalStatusAsync(claim, status, Token))));
        await Ledger.RecordAsync(claim, Round(cost: 0.159445m, outcome: outcome), Token);
        Assert.AreEqual(159_445L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        Assert.AreEqual(840_555L, await ReadAsync("SELECT released_micro_usd FROM claims;"));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(claim, Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(2), Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.ClaimAsync(claim, Token));
        await Ledger.ClaimAsync(Claim("next", maximum: 0.840555m, monthly: 1), Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Ledger.ClaimAsync(Claim("over", maximum: 0.000001m, monthly: 1), Token));
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
    }

    [TestMethod]
    public async Task ClosureBeforeAnyRequestReleasesFullReservation()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.RecordFinalStatusAsync(claim, "stale", Token);
        await Ledger.RecordFinalStatusAsync(claim, "stale", Token);
        Assert.AreEqual(0L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(), Token));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(claim, Token));
    }

    [TestMethod]
    public async Task PendingRequestRetainsFundsUntilLateKnownSettlementInOriginalMonth()
    {
        CycleClaim claim = Claim();
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.EnsureActiveAsync(claim, Token);
        await Ledger.RecordAsync(claim, Round(), Token);
        await Ledger.EnsureActiveAsync(claim, Token);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.EnsureActiveAsync(claim, Token));
        await Ledger.RecordFinalStatusAsync(claim, "human-review-required", Token);
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));

        clock.Now = clock.Now.AddMonths(1);
        await Ledger.ClaimAsync(Claim("next-month"), Token);
        await Ledger.RecordAsync(claim, Round(2, 0.2m), Token);
        await Ledger.RecordAsync(claim, Round(2, 0.2m), Token);
        await Ledger.RecordFinalStatusAsync(claim, "human-review-required", Token);
        Assert.AreEqual(300_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets WHERE month = '2026-01';"));
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets WHERE month = '2026-02';"));
        await Assert.ThrowsExceptionAsync<ContractException>(() => Ledger.RecordAsync(claim, Round(3), Token));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClosureRetainsUnknownBillingAndOverrunEvenAfterRetries(bool overrun)
    {
        CycleClaim claim = Claim();
        ReviewRound round = overrun ? Round(cost: 1.2m, outcome: "budget-exceeded")
            : Round(cost: null, outcome: "failed");
        await Ledger.ClaimAsync(claim, Token);
        await Ledger.EnsureActiveAsync(claim, Token);
        await Ledger.RecordFinalStatusAsync(claim, "human-review-required", Token);
        await Ledger.RecordAsync(claim, round, Token);
        await Ledger.RecordAsync(claim, round, Token);
        await Ledger.RecordFinalStatusAsync(claim, "human-review-required", Token);
        Assert.AreEqual(overrun ? 1_200_000L : 1_000_000L,
            await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        Assert.AreEqual(0L, await ReadAsync("SELECT released_micro_usd FROM claims;"));
    }

    [TestMethod]
    public async Task VersionFourMigrationRetainsLegacyReservationsAndSettlesNewClaims()
    {
        CycleClaim legacy = Claim();
        await Ledger.ClaimAsync(legacy, Token);
        await Ledger.RecordAsync(legacy, Round(), Token);
        await Ledger.RecordFinalStatusAsync(legacy, "complete", Token);
        await ReadAsync("""
            UPDATE monthly_budgets SET reserved_micro_usd = 1000000;
            ALTER TABLE claims DROP COLUMN settlement_eligible;
            ALTER TABLE claims DROP COLUMN request_pending;
            ALTER TABLE claims DROP COLUMN released_micro_usd;
            PRAGMA user_version = 4;
            """);
        await Ledger.RecordFinalStatusAsync(legacy, "complete", Token);
        Assert.AreEqual(1_000_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        CycleClaim next = Claim("new");
        await Ledger.ClaimAsync(next, Token);
        await Ledger.RecordAsync(next, Round(1, 0.2m), Token);
        await Ledger.RecordAsync(next, Round(2, 0.3m), Token);
        await Ledger.RecordFinalStatusAsync(next, "incomplete", Token);
        Assert.AreEqual(1_500_000L, await ReadAsync("SELECT reserved_micro_usd FROM monthly_budgets;"));
        Assert.AreEqual(2L, await ReadAsync("SELECT count(*) FROM claims;"));
        Assert.AreEqual(3L, await ReadAsync("SELECT count(*) FROM rounds;"));
    }
}
