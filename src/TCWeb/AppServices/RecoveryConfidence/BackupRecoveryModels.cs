namespace TradeControl.Web.AppServices.BackupRecovery;

public enum BackupProtectionState : byte
{
    Protected = 0,
    Attention = 1,
    Unavailable = 2
}

public sealed record BackupRecoveryEvidence(
    bool IsManaged,
    BackupProtectionState State,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset? EarliestRecoverableAtUtc,
    DateTimeOffset? LatestRecoverableAtUtc,
    int? ShortTermRetentionDays,
    int? DifferentialBackupIntervalHours,
    string BackupStorageRedundancy,
    bool GeoRestoreAvailable,
    bool LongTermRetentionEvidenceAvailable,
    string LongTermRetentionPolicy,
    string LongTermRetentionImmutability,
    IReadOnlyList<DateTimeOffset> LongTermRestorePointsUtc,
    string CapabilityMessage)
{
    public bool IsStale(DateTimeOffset now) => now - ObservedAtUtc > TimeSpan.FromMinutes(15);
}

public interface IBackupRecoveryProvider
{
    bool SupportsEvidence { get; }
    Task<BackupRecoveryEvidence> GetEvidenceAsync(CancellationToken cancellationToken = default);
}
