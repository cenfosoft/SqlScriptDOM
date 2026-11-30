namespace AdversarialReview;

public static class RiskStage
{
    public const string LowRiskLabel = "adversarial-review:low-risk";
    public const string HumanReviewLabel = "adversarial-review:human-review";

    // assessor is null when no JEV credential is configured; the result then requires human review.
    public static async Task<RiskSection> EvaluateAsync(
        AuditReport review, IReadOnlyList<PullRequestFile> files, IReadOnlyDictionary<string, byte[]> evidenceFiles,
        RiskRubric rubric, JevRiskAssessor? assessor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(rubric);
        if (review.Status == "stale")
            return Skipped(rubric, ["The evaluated head SHA is stale; no risk assessment was requested."]);
        RiskSignalResult collected = RiskSignalCollector.Collect(files, review, evidenceFiles);
        if (collected.Signals is null)
            return Skipped(rubric, collected.Missing) with { Missing = collected.Missing };
        RiskFactors factors = rubric.Classify(collected.Signals);
        if (assessor is null)
            return new(rubric.Version, collected.Signals, factors, null,
                new(false, ["No JEV credential is configured; the risk assessment was not requested."]),
                [], HumanReviewLabel, "pending", "not-eligible");
        JevRiskAssessment assessment = await assessor.AssessAsync(rubric, factors, cancellationToken);
        RiskDecision decision = JevRiskAssessor.Decide(factors, assessment);
        if (review.Status != "complete")
            decision = new(false, [.. decision.Reasons, "The adversarial review audit is incomplete; see blockers."]);
        if (files.Any(f => IsSensitivePath(f.Path) || (f.PreviousPath is not null && IsSensitivePath(f.PreviousPath))))
            decision = new(false, [.. decision.Reasons, "Changes to sensitive validation or review paths require human review."]);
        return new(rubric.Version, collected.Signals, factors, assessment, decision, [],
            decision.EligibleForLowRiskLabel ? LowRiskLabel : HumanReviewLabel, "pending",
            decision.EligibleForLowRiskLabel ? "pending" : "not-eligible");
    }

    private static RiskSection Skipped(RiskRubric rubric, string[] reasons) =>
        new(rubric.Version, null, null, null, new(false, reasons), [], HumanReviewLabel, "pending", "not-eligible");

    private static bool IsSensitivePath(string path)
    {
        if (path.StartsWith("Test/", StringComparison.OrdinalIgnoreCase))
            return false;
        string[] prefixes = [".github/", "adversarial-review/", "tools/", "scripts/"];
        string[] extensions = [".props", ".targets", ".csproj", ".proj", ".sln", ".slnx"];
        string[] names = ["global.json", "NuGet.config", ".editorconfig", ".semgrep.yml"];
        return prefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            || names.Contains(path.Split('/')[^1], StringComparer.OrdinalIgnoreCase);
    }
}
