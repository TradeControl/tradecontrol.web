using TradeControl.Web.AppServices.SupportWorkflow;

internal static class DurableNotificationWorkflowTests
{
    public static async Task<int> RunAsync()
    {
        var assertions = 0;

        void Assert(bool condition, string message)
        {
            assertions++;
            if (!condition)
                throw new InvalidOperationException(message);
        }

        var events = new List<string>();
        var committedAt = new DateTimeOffset(2026, 12, 17, 13, 0, 0, TimeSpan.Zero);
        var result = await DurableNotificationWorkflow.CommitThenNotifyAsync(
            _ =>
            {
                events.Add("committed");
                return Task.FromResult(committedAt);
            },
            _ =>
            {
                events.Add("send-attempted");
                return Task.FromException(new InvalidOperationException("Test-only sender failure."));
            },
            (state, failure, _) =>
            {
                events.Add($"notification:{state}:{failure}");
                return Task.CompletedTask;
            });

        Assert(result.CommittedValue == committedAt,
            "A notification failure discarded the committed support-request result.");
        Assert(!result.NotificationSent,
            "A failing support sender was reported as successful.");
        Assert(events.SequenceEqual([
                "committed",
                "send-attempted",
                "notification:Failed:DeliveryFailed"
            ]),
            "Support notification was not attempted strictly after the durable commit or its failure was not recorded.");

        events.Clear();
        var stateWriteFailure = await DurableNotificationWorkflow.CommitThenNotifyAsync(
            _ =>
            {
                events.Add("committed");
                return Task.FromResult("SR-TEST");
            },
            _ => Task.FromException(new InvalidOperationException("Test-only sender failure.")),
            (_, _, _) => Task.FromException(new InvalidOperationException("Test-only state-write failure.")));

        Assert(stateWriteFailure.CommittedValue == "SR-TEST" && !stateWriteFailure.NotificationSent,
            "A secondary notification-state failure obscured the durable support request.");

        return assertions;
    }
}
