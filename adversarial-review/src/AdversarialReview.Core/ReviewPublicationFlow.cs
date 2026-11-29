namespace AdversarialReview;

public static class ReviewPublicationFlow
{
    public static async Task<AuditReport> PublishAsync(
        AuditReport report,
        Func<AuditReport, CancellationToken, Task<PublishedComment>> publish,
        Func<string, CancellationToken, Task<string>> applyLabel,
        Func<CancellationToken, Task<string>> enableAutoMerge,
        Func<CancellationToken, Task<string>> disableAutoMerge,
        CancellationToken cancellationToken)
    {
        RiskSection risk = report.Risk ?? throw new ContractException("Risk assessment is required before publication.");
        PublishedComment published = await publish(report, cancellationToken);
        if (published.MarkedStale || report.Status == "stale")
            return report with { Risk = risk with { LabelOutcome = "skipped", AutoMergeOutcome = "skipped" } };

        string labelOutcome;
        try { labelOutcome = await applyLabel(risk.Label!, cancellationToken); }
        catch (Exception error) when (error is HttpRequestException or ContractException) { labelOutcome = "failed"; }

        string mergeOutcome;
        try
        {
            mergeOutcome = !risk.Decision.EligibleForLowRiskLabel || labelOutcome != "applied"
                ? await disableAutoMerge(cancellationToken)
                : await enableAutoMerge(cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or ContractException) { mergeOutcome = "failed"; }
        report = report with { Risk = risk with { LabelOutcome = labelOutcome, AutoMergeOutcome = mergeOutcome } };
        await publish(report, cancellationToken);
        return report;
    }
}
