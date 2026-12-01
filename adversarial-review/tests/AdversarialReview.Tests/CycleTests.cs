using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AdversarialReview.Tests;

[TestClass]
public sealed class CycleTests
{
    private sealed class Provider : IReviewProvider
    {
        public List<ModelRequest> Requests { get; } = [];
        public Func<ModelRequest, CancellationToken, Task<ModelResponse>> Respond { get; set; } =
            (_, _) => Task.FromResult(new ModelResponse("[]", 10, 5, 1, 0.1m));
        public bool IsAvailable(ModelEntry model) => true;
        public Task<ModelResponse> ReviewAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Respond(request, cancellationToken);
        }
    }

    // Test-only ledger. It deliberately does not implement production durability.
    private sealed class Ledger : IReviewSpendLedger
    {
        public bool RejectClaim { get; set; }
        public bool Claimed { get; private set; }
        public string? FinalStatus { get; private set; }
        public DateTimeOffset Expires { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1);
        public List<ReviewRound> Records { get; } = [];
        public Task ClaimAsync(CycleClaim claim, CancellationToken cancellationToken)
        {
            if (Claimed || RejectClaim) throw new ContractException("Claim unavailable.");
            Claimed = true;
            return Task.CompletedTask;
        }
        public Task RecordAsync(CycleClaim claim, ReviewRound round, CancellationToken cancellationToken)
        {
            Records.Add(round);
            return Task.CompletedTask;
        }
        public Task<DateTimeOffset> EnsureActiveAsync(CycleClaim claim, CancellationToken cancellationToken) =>
            Task.FromResult(Expires);
        public Task RecordFinalStatusAsync(CycleClaim claim, string status, CancellationToken cancellationToken)
        {
            FinalStatus = status;
            return Task.CompletedTask;
        }
    }

    private static Task<CycleResult> Run(
        Provider provider, Ledger ledger, ReviewConfiguration? config = null,
        Func<CancellationToken, Task<PullRequestState>>? readState = null,
        CheckResult[]? checks = null, ReviewRound[]? history = null, ReviewFile[]? files = null,
        CaptureRejectedReply? capture = null, string[]? secrets = null)
    {
        var context = new ReviewContext(FoundationTests.Sha, FoundationTests.OtherSha,
            "Trusted guidance", "Untrusted diff", files ?? [], [], []);
        return new ReviewCycle(provider, ledger, captureRejectedReply: capture).RunAsync(config ?? FoundationTests.Config(),
            FoundationTests.Run(), new("allancascante", "adversarial-review:run", FoundationTests.Sha,
                "label-event-1", true, false), context, checks ?? FoundationTests.Checks(), history ?? [],
            readState ?? (_ => Task.FromResult(new PullRequestState(FoundationTests.Sha, true, false))),
            10000, secrets ?? [], CancellationToken.None);
    }

    [TestMethod]
    public async Task CompleteCycleRotatesModelsAndPersistsEachRound()
    {
        var provider = new Provider();
        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger, capture: (_, _, _, _) =>
            throw new AssertFailedException("Accepted responses must not be captured."));
        Assert.AreEqual("complete", result.Report.Status);
        CollectionAssert.AreEqual(new[] { "first", "second", "first" },
            provider.Requests.Select(r => r.Model.Model).ToArray());
        Assert.AreEqual(3, ledger.Records.Count);
        Assert.AreEqual(3, provider.Requests.Select(r => r.RequestIdentity).Distinct().Count());
        Assert.AreEqual(0.8m, provider.Requests[2].MaximumCostUsd);
        CollectionAssert.AreEqual(new[] { 1000, 990, 980 }, provider.Requests.Select(r => r.MaxInputTokens).ToArray());
        CollectionAssert.AreEqual(new[] { 500, 495, 490 }, provider.Requests.Select(r => r.MaxOutputTokens).ToArray());
        Assert.AreEqual("complete", ledger.FinalStatus);
        await Assert.ThrowsExceptionAsync<ContractException>(() => Run(provider, ledger));
        Assert.AreEqual(3, provider.Requests.Count);
    }

    [TestMethod]
    public async Task ShippedBudgetAllowsThreeFullOutputRoundsWithoutResettingSpend()
    {
        var config = ReviewConfiguration.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config", "review.json")));
        var provider = new Provider { Respond = (_, _) => Task.FromResult(new ModelResponse("[]", 10, 8192, 1, 1.5m)) };
        var result = await Run(provider, new Ledger(), config);
        Assert.AreEqual("complete", result.Report.Status);
        CollectionAssert.AreEqual(new[] { 8192, 8192, 8192 }, provider.Requests.Select(r => r.MaxOutputTokens).ToArray());
        CollectionAssert.AreEqual(new[] { 5m, 3.5m, 2m }, provider.Requests.Select(r => r.MaximumCostUsd).ToArray());
    }

    [TestMethod]
    public async Task DisabledFailedChecksAndDeniedClaimNeverCallProvider()
    {
        foreach (var situation in new[] { "disabled", "checks", "claim" })
        {
            var provider = new Provider();
            var ledger = new Ledger { RejectClaim = situation == "claim" };
            await Assert.ThrowsExceptionAsync<ContractException>(() => Run(provider, ledger,
                FoundationTests.Config() with { Enabled = situation != "disabled" },
                checks: situation == "checks" ? [] : null));
            Assert.AreEqual(0, provider.Requests.Count);
        }
    }

    [TestMethod]
    public async Task NewCommitBetweenRoundsStopsCallsAndMarksStale()
    {
        int reads = 0;
        var provider = new Provider();
        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger, readState: _ =>
            Task.FromResult(new PullRequestState(++reads > 2 ? FoundationTests.OtherSha : FoundationTests.Sha, true, false)));
        Assert.AreEqual(1, provider.Requests.Count);
        Assert.AreEqual("stale", result.Report.Status);
    }

    [TestMethod]
    public async Task PriorHistoryRotatesAcrossAuthorizedCycles()
    {
        var provider = new Provider();
        await Run(provider, new Ledger(), history: [FoundationTests.Round(1, "first")]);
        Assert.AreEqual("second", provider.Requests[0].Model.Model);
        var malformed = new Provider();
        await Assert.ThrowsExceptionAsync<ContractException>(() =>
            Run(malformed, new Ledger(), history: [FoundationTests.Round(2, "first")]));
        Assert.AreEqual(0, malformed.Requests.Count);
    }

    [TestMethod]
    public async Task MalformedOutputIsRecordedAndNotRetried()
    {
        var provider = new Provider { Respond = (_, _) => Task.FromResult(new ModelResponse("```[]```", 10, 5, 1, 0.1m)) };
        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger);
        Assert.AreEqual("incomplete", result.Report.Status);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
        Assert.AreEqual("malformed", ledger.Records.Single().Outcome);
        Assert.AreEqual(1, provider.Requests.Count);
    }

    [TestMethod]
    public async Task RejectedReplyCanBeDecryptedWithoutPublishingIt()
    {
        const string marker = "private-reply-sentinel";
        const string secret = "test-credential-only";
        string reply = $"```json\n{marker}: {secret}\n```";
        var provider = new Provider { Respond = (_, _) => Task.FromResult(new ModelResponse(reply, 10, 5, 1, 0.1m)) };
        DirectoryInfo temp = Directory.CreateTempSubdirectory("review-cms-");
        try
        {
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=offline-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            string recipient = Path.Combine(temp.FullName, "recipient.pem");
            File.WriteAllText(recipient, cert.ExportCertificatePem());
            const string openssl = "openssl";
            var capture = new EncryptedReplyCapture(temp.FullName, openssl);
            Task? saved = null;
            var result = await Run(provider, new Ledger(), secrets: [secret],
                capture: (run, round, reason, response) => saved = capture.SaveAsync(run, round, reason, response));
            Assert.IsNotNull(saved);
            await saved; // Surface the original exception for this synthetic fixture, not in the live audit.
            string publicOutput = Contracts.Write(result.Report, "audit-report") + ReportRenderer.Render(result.Report)
                + string.Join("\n", result.Diagnostics);
            Assert.IsFalse(publicOutput.Contains(marker, StringComparison.Ordinal));
            Assert.IsFalse(publicOutput.Contains(secret, StringComparison.Ordinal));
            string cipher = Path.Combine(temp.FullName, "malformed-response.cms");
            CollectionAssert.AreEquivalent(new[] { recipient, cipher }, Directory.GetFiles(temp.FullName));
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(cipher)).Contains(marker, StringComparison.Ordinal));

            string testKey = Path.Combine(temp.FullName, "ephemeral.pem");
            File.WriteAllText(testKey, rsa.ExportPkcs8PrivateKeyPem());
            var start = new ProcessStartInfo(openssl)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "cms", "-decrypt", "-inform", "DER", "-in", cipher, "-recip", recipient, "-inkey", testKey }
            };
            using Process decrypt = Process.Start(start)!;
            string plaintext = await decrypt.StandardOutput.ReadToEndAsync();
            await decrypt.WaitForExitAsync();
            Assert.AreEqual(0, decrypt.ExitCode, await decrypt.StandardError.ReadToEndAsync());
            using var diagnostic = JsonDocument.Parse(plaintext);
            JsonElement data = diagnostic.RootElement;
            Assert.AreEqual(reply.Replace(secret, "[REDACTED]"), data.GetProperty("response").GetString());
            StringAssert.Contains(data.GetProperty("reason").GetString(), "Malformed JSON");
            Assert.AreEqual(FoundationTests.Sha, data.GetProperty("headSha").GetString());
            Assert.AreEqual(result.Report.Run.WorkflowRunId, data.GetProperty("workflowRunId").GetInt64());
            Assert.AreEqual(1, data.GetProperty("round").GetInt32());
            Assert.AreEqual("first", data.GetProperty("model").GetString());
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task CaptureFailureKeepsKnownCostAndStopsWithoutRetry()
    {
        var ledger = new Ledger();
        var provider = new Provider { Respond = (_, _) => Task.FromResult(new ModelResponse("invalid", 10, 5, 1, 0.1m)) };
        var result = await Run(provider, ledger, capture: (_, round, _, _) =>
        {
            Assert.AreEqual(round, ledger.Records.Single());
            throw new IOException("private-capture-error");
        });
        Assert.AreEqual("malformed", result.Report.Rounds.Single().Outcome);
        Assert.AreEqual(0.1m, ledger.Records.Single().EstimatedCostUsd);
        Assert.AreEqual("human-review-required", ledger.FinalStatus);
        Assert.AreEqual(1, provider.Requests.Count);
        Assert.AreEqual(0, result.Report.Findings.Length);
        StringAssert.Contains(string.Join("", result.Diagnostics), "Could not save encrypted");
        Assert.IsFalse(ReportRenderer.Render(result.Report).Contains("private-capture-error", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ProviderFailureRetainsUnknownUsageAndDoesNotRetry()
    {
        var provider = new Provider { Respond = (_, _) => throw new HttpRequestException("Do not log provider payload") };
        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger);
        Assert.AreEqual("incomplete", result.Report.Status);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
        Assert.IsNull(ledger.Records.Single().EstimatedCostUsd);
        Assert.AreEqual("failed", ledger.Records.Single().Outcome);
        Assert.IsFalse(string.Join("", result.Diagnostics).Contains("provider payload", StringComparison.Ordinal));
        Assert.AreEqual(1, provider.Requests.Count);
    }

    [TestMethod]
    public async Task SafeProviderDiagnosticIsReportedWithoutProviderPayload()
    {
        var provider = new Provider { Respond = (_, _) =>
            throw new ProviderFailureException(ProviderFailure.SessionAuthorization, 403) };
        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger);
        StringAssert.Contains(string.Join(" ", result.Report.Limitations), "SessionAuthorization; HTTP 403");
        Assert.AreEqual("failed", ledger.Records.Single().Outcome);
        Assert.IsNull(ledger.Records.Single().EstimatedCostUsd);
        Assert.AreEqual(1, provider.Requests.Count);
    }

    [TestMethod]
    public async Task ExhaustedBudgetStopsSubsequentRounds()
    {
        var provider = new Provider { Respond = (_, _) => Task.FromResult(new ModelResponse("[]", 10, 5, 1, 1m)) };
        CycleResult result = await Run(provider, new Ledger());
        Assert.AreEqual(1, provider.Requests.Count);
        Assert.AreEqual("incomplete", result.Report.Status);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
        Assert.AreEqual("completed", result.Report.Rounds.Single().Outcome);
        Assert.AreEqual(10, result.Report.Rounds.Single().InputTokens);
        StringAssert.Contains(string.Join("", result.Diagnostics), "Per-authorization budget exhausted");
    }

    [TestMethod]
    public async Task SessionTokenBudgetsAccumulateAcrossRoundsAndStopInferenceAtTheLimit()
    {
        var provider = new Provider
        {
            Respond = (request, _) => Task.FromResult(new ModelResponse("[]",
                Math.Min(10, request.MaxInputTokens), Math.Min(5, request.MaxOutputTokens), 1, 0.1m))
        };
        ReviewConfiguration config = FoundationTests.Config();
        config = config with
        {
            Limits = config.Limits with { MaxInputTokens = 25, MaxOutputTokens = 7 }
        };
        var ledger = new Ledger();

        CycleResult result = await Run(provider, ledger, config);

        Assert.AreEqual(2, provider.Requests.Count);
        CollectionAssert.AreEqual(new[] { 25, 15 }, provider.Requests.Select(r => r.MaxInputTokens).ToArray());
        CollectionAssert.AreEqual(new[] { 7, 2 }, provider.Requests.Select(r => r.MaxOutputTokens).ToArray());
        Assert.AreEqual("human-review-required", ledger.FinalStatus);
        StringAssert.Contains(string.Join("", result.Diagnostics), "token budget exhausted");
    }

    [TestMethod]
    public async Task ThirdRoundUnresolvedCriticalFindingEscalatesToHumanReview()
    {
        Finding critical = new("1.0", "CRITICAL-1", FoundationTests.Sha, "reviewer", "security",
            "critical", 0.95m, "Critical issue", "Unresolved critical issue.",
            [new("file", "src/example.cs", "Relevant source evidence.", 1, 2)],
            "Review and remediate.", "unreviewed");
        string findings = System.Text.Json.JsonSerializer.Serialize(new[] { critical }, Contracts.JsonOptions);
        var provider = new Provider
        {
            Respond = (request, _) => Task.FromResult(new ModelResponse(
                request.RequestIdentity.EndsWith(":3", StringComparison.Ordinal) ? findings : "[]",
                10, 5, 1, 0.1m))
        };
        var ledger = new Ledger();

        CycleResult result = await Run(provider, ledger, files: [new("src/example.cs", 2)]);

        Assert.AreEqual(3, provider.Requests.Count);
        Assert.AreEqual("incomplete", result.Report.Status);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
        Assert.AreEqual("completed", result.Report.Rounds.Single(r => r.Number == 3).Outcome);
        Assert.AreEqual("CRITICAL-1", result.Report.Findings.Single().Id);
        Assert.AreEqual("critical", result.Report.Findings.Single().Severity);
        Assert.AreEqual("unreviewed", result.Report.Findings.Single().Disposition);
        Assert.AreEqual("human-review-required", ledger.FinalStatus);
        StringAssert.Contains(ReportRenderer.Render(result.Report), "Human Review Required");
    }

    [TestMethod]
    public async Task ElevatedRiskStopsFurtherModelCallsImmediately()
    {
        Finding high = new("1.0", "HIGH-1", FoundationTests.Sha, "reviewer", "security",
            "high", 0.9m, "High issue", "Unresolved high issue.",
            [new("file", "src/example.cs", "Relevant source evidence.", 1, 2)],
            "Review and remediate.", "unreviewed");
        string findings = System.Text.Json.JsonSerializer.Serialize(new[] { high }, Contracts.JsonOptions);
        var provider = new Provider
        {
            Respond = (_, _) => Task.FromResult(new ModelResponse(findings, 10, 5, 1, 0.1m))
        };

        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger, files: [new("src/example.cs", 2)]);

        Assert.AreEqual(1, provider.Requests.Count);
        Assert.AreEqual("incomplete", result.Report.Status);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
        Assert.AreEqual("completed", result.Report.Rounds.Single().Outcome);
        Assert.AreEqual("HIGH-1", result.Report.Findings.Single().Id);
        Assert.AreEqual("high", result.Report.Findings.Single().Severity);
        Assert.AreEqual("unreviewed", result.Report.Findings.Single().Disposition);
        Assert.AreEqual("human-review-required", ledger.FinalStatus);
    }

    [TestMethod]
    public async Task ConfigurationCannotRaiseTheThreeRoundHardLimit()
    {
        var config = FoundationTests.Config() with { Rounds = ReviewConfiguration.MaxRounds + 1 };
        var provider = new Provider();

        await Assert.ThrowsExceptionAsync<ContractException>(() => Run(provider, new Ledger(), config));

        Assert.AreEqual(0, provider.Requests.Count);
    }

    [TestMethod]
    public async Task ReportedOverrunRetainsUsageAndStopsWithoutAcceptingFindings()
    {
        Finding high = new("1.0", "HIGH-OVERBUDGET", FoundationTests.Sha, "reviewer", "security",
            "high", 0.95m, "High issue", "Unresolved high issue.",
            [new("file", "src/example.cs", "Relevant source evidence.", 1, 2)],
            "Review and remediate.", "unreviewed");
        string findings = System.Text.Json.JsonSerializer.Serialize(new[] { high }, Contracts.JsonOptions);
        var provider = new Provider
        {
            Respond = (_, _) => Task.FromResult(new ModelResponse(findings, 2000, 5, 1, 0.1m))
        };
        var ledger = new Ledger();
        CycleResult result = await Run(provider, ledger);
        Assert.AreEqual(1, provider.Requests.Count);
        Assert.AreEqual("budget-exceeded", ledger.Records.Single().Outcome);
        Assert.AreEqual(2000, ledger.Records[0].InputTokens);
        Assert.AreEqual(0.1m, ledger.Records[0].EstimatedCostUsd);
        Assert.AreEqual(0, result.Report.Findings.Length);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
        StringAssert.Contains(string.Join("", result.Diagnostics), "actual usage was retained");
    }

    [TestMethod]
    public async Task TokenAndCostOverrunAreRecordedInSqliteWithReservationRetained()
    {
        string database = Path.GetFullPath($".budget-overrun-{Guid.NewGuid():N}.db");
        try
        {
            int calls = 0;
            var provider = new Provider
            {
                Respond = (_, _) => Task.FromResult(++calls == 1
                    ? new ModelResponse("[]", 600, 30, 1, 0.9m)
                    : new ModelResponse("[]", 600, 30, 1, 0.2m))
            };
            var ledger = new SqliteReviewSpendLedger(database);
            ReviewConfiguration config = FoundationTests.Config() with
            {
                Limits = FoundationTests.Config().Limits with { MaxInputTokens = 1000, MaxOutputTokens = 100 }
            };
            ReviewRun run = FoundationTests.Run();
            var context = new ReviewContext(FoundationTests.Sha, FoundationTests.OtherSha,
                "Trusted guidance", "Untrusted diff", [], [], []);
            Task<CycleResult> ExecuteCycle() => new ReviewCycle(provider, ledger).RunAsync(config, run,
                new("allancascante", "adversarial-review:run", FoundationTests.Sha, "label-event-1", true, false),
                context, FoundationTests.Checks(), [],
                _ => Task.FromResult(new PullRequestState(FoundationTests.Sha, true, false)),
                10000, [], CancellationToken.None);

            CycleResult result = await ExecuteCycle();

            Assert.AreEqual(2, provider.Requests.Count);
            CollectionAssert.AreEqual(new[] { 1000, 400 }, provider.Requests.Select(r => r.MaxInputTokens).ToArray());
            Assert.AreEqual("completed", result.Report.Rounds[0].Outcome);
            Assert.AreEqual("budget-exceeded", result.Report.Rounds[1].Outcome);
            Assert.AreEqual(600, result.Report.Rounds[1].InputTokens);
            Assert.AreEqual(30, result.Report.Rounds[1].OutputTokens);
            Assert.AreEqual(0.2m, result.Report.Rounds[1].EstimatedCostUsd);
            Assert.AreEqual("incomplete", result.Report.Status);
            Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));

            CycleClaim claim = new(run.Repository, run.PullRequest, run.HeadSha, run.AuthorizationId,
                config.Limits.PerAuthorizationUsd!.Value, config.Limits.MonthlyUsd!.Value,
                config.Rounds!.Value, "allancascante", "adversarial-review:run");
            await ledger.RecordAsync(claim, result.Report.Rounds[1], CancellationToken.None);

            ReviewRound[] history = await ledger.ReadHistoryAsync(
                run.Repository, run.PullRequest, run.HeadSha, CancellationToken.None, run.AuthorizationId);
            Assert.AreEqual(2, history.Length);
            Assert.AreEqual(600, history[1].InputTokens);
            Assert.AreEqual(0.2m, history[1].EstimatedCostUsd);
            using SqliteConnection connection = new($"Data Source={database};Pooling=False");
            await connection.OpenAsync();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT (SELECT reserved_micro_usd FROM monthly_budgets),
                    (SELECT sum(cost_micro_usd) FROM rounds),
                    (SELECT final_status FROM claims);
                """;
            using SqliteDataReader reader = await command.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync());
            Assert.AreEqual(1_100_000L, reader.GetInt64(0));
            Assert.AreEqual(1_100_000L, reader.GetInt64(1));
            Assert.AreEqual("human-review-required", reader.GetString(2));
        }
        finally
        {
            foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
                File.Delete(database + suffix);
        }
    }

    [TestMethod]
    public async Task TimedOutRequestDoesNotRetry()
    {
        var provider = new Provider
        {
            Respond = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new("[]", 0, 0, 0, 0);
            }
        };
        var config = FoundationTests.Config();
        CycleResult result = await Run(provider, new Ledger(),
            config with { Limits = config.Limits with { TimeoutSeconds = 1 } });
        Assert.AreEqual(1, provider.Requests.Count);
        Assert.AreEqual("incomplete", result.Report.Status);
        Assert.IsTrue(AuditEngine.RequiresHumanReview(result.Report));
    }

    [TestMethod]
    public async Task ExpiredLeasePreventsProviderCall()
    {
        var provider = new Provider();
        CycleResult result = await Run(provider, new Ledger { Expires = DateTimeOffset.UtcNow.AddMinutes(-1) });
        Assert.AreEqual(0, provider.Requests.Count);
        Assert.AreEqual("incomplete", result.Report.Status);
    }

    [TestMethod]
    public async Task CompleteCycleWithSqlitePreventsReplayAcrossInstances()
    {
        string path = Path.Combine(Path.GetTempPath(), $"scriptdom-cycle-{Guid.NewGuid():N}.db");
        try
        {
            var provider = new Provider();
            var config = FoundationTests.Config();
            var context = new ReviewContext(FoundationTests.Sha, FoundationTests.OtherSha,
                "Trusted instructions", "Untrusted diff", [], [], []);
            var authorization = new AuthorizationContext("allancascante", "adversarial-review:run",
                FoundationTests.Sha, "label-event-1", true, false);
            Task<CycleResult> Invoke(IReviewSpendLedger ledger) =>
                new ReviewCycle(provider, ledger).RunAsync(config, FoundationTests.Run(), authorization,
                    context, FoundationTests.Checks(), [],
                    _ => Task.FromResult(new PullRequestState(FoundationTests.Sha, true, false)),
                    10000, [], CancellationToken.None);
            CycleResult result = await Invoke(new SqliteReviewSpendLedger(path));
            Assert.AreEqual("complete", result.Report.Status);
            Assert.AreEqual(3, provider.Requests.Count);
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT final_status, head_sha, authorized_actor, authorization_label,
                        released_micro_usd, request_pending,
                        (SELECT reserved_micro_usd FROM monthly_budgets)
                    FROM claims;
                    """;
                using var reader = await command.ExecuteReaderAsync();
                Assert.IsTrue(await reader.ReadAsync());
                Assert.AreEqual("complete", reader.GetString(0));
                Assert.AreEqual(FoundationTests.Sha, reader.GetString(1));
                Assert.AreEqual("allancascante", reader.GetString(2));
                Assert.AreEqual("adversarial-review:run", reader.GetString(3));
                Assert.AreEqual(700_000L, reader.GetInt64(4));
                Assert.AreEqual(0L, reader.GetInt64(5));
                Assert.AreEqual(300_000L, reader.GetInt64(6));
            }
            await Assert.ThrowsExceptionAsync<ContractException>(() => Invoke(new SqliteReviewSpendLedger(path)));
            Assert.AreEqual(3, provider.Requests.Count);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }
}
