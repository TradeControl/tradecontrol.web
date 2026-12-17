namespace TradeControl.Web.AppServices.SupportWorkflow;

public readonly record struct DurableNotificationResult<T>(T CommittedValue, bool NotificationSent);

/// <summary>
/// Commits a support request before attempting its best-effort notification.
/// A delivery or notification-state failure must never make a committed request
/// appear to have been lost.
/// </summary>
public static class DurableNotificationWorkflow
{
    public static async Task<DurableNotificationResult<T>> CommitThenNotifyAsync<T>(
        Func<CancellationToken, Task<T>> commit,
        Func<CancellationToken, Task> send,
        Func<string, string?, CancellationToken, Task> recordNotification,
        CancellationToken cancellationToken = default)
    {
        var committedValue = await commit(cancellationToken);

        try
        {
            await send(cancellationToken);
            await recordNotification("Sent", null, cancellationToken);
            return new(committedValue, true);
        }
        catch (Exception)
        {
            try
            {
                await recordNotification("Failed", "DeliveryFailed", cancellationToken);
            }
            catch
            {
                // The request is already durable. A notification-state update must not make
                // the caller believe that the support request itself was lost.
            }

            return new(committedValue, false);
        }
    }
}
