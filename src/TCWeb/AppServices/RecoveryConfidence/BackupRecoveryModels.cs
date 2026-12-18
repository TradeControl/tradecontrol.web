namespace TradeControl.Web.AppServices.BackupRecovery;

public enum BackupProtectionState : byte
{
    Protected = 0,
    Attention = 1,
    Unavailable = 2
}

public sealed class BackupRecoveryOptions
{
    public const string SectionName = "BackupRecovery";

    public int? RecoveryPointObjectiveMinutes { get; set; }
    public int? RecoveryTimeObjectiveMinutes { get; set; }
    public DateTimeOffset? LastSuccessfulExerciseAtUtc { get; set; }
    public int? LastSuccessfulExerciseDurationMinutes { get; set; }
    public decimal? LastSuccessfulExercisePointAgeMinutes { get; set; }
    public DateTimeOffset? NextExerciseDueAtUtc { get; set; }
}

public sealed record RecoveryServiceEvidence(
    int? RecoveryPointObjectiveMinutes,
    int? RecoveryTimeObjectiveMinutes,
    DateTimeOffset? LastSuccessfulExerciseAtUtc,
    int? LastSuccessfulExerciseDurationMinutes,
    decimal? LastSuccessfulExercisePointAgeMinutes,
    DateTimeOffset? NextExerciseDueAtUtc);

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
    RecoveryServiceEvidence Service,
    string CapabilityMessage)
{
    public bool IsStale(DateTimeOffset now) => now - ObservedAtUtc > TimeSpan.FromMinutes(15);
}

public interface IBackupRecoveryProvider
{
    bool SupportsEvidence { get; }
    Task<BackupRecoveryEvidence> GetEvidenceAsync(CancellationToken cancellationToken = default);
}
