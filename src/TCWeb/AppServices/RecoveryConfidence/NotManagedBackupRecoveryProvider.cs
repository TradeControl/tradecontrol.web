namespace TradeControl.Web.AppServices.BackupRecovery;

public sealed class NotManagedBackupRecoveryProvider : IBackupRecoveryProvider
{
    public bool SupportsEvidence => false;

    public Task<BackupRecoveryEvidence> GetEvidenceAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new BackupRecoveryEvidence(
            false,
            BackupProtectionState.Unavailable,
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            null,
            "Not reported",
            false,
            false,
            "Not reported",
            "Not reported",
            [],
            new RecoveryServiceEvidence(null, null, null, null, null, null),
            "Backup evidence is not managed by this deployment."));
}
