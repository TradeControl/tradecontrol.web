namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class DatabaseCapacityOptions
{
    public const string SectionName = "DatabaseCapacity";
    public bool ChangesEnabled { get; set; } = true;
    public string ChangesDisabledReason { get; set; } =
        "Database capacity changes are disabled by the platform operator.";
    public decimal BasicSafetyThresholdGb { get; set; } = 1.5m;
    public int WorkerPollSeconds { get; set; } = 10;
    public int ScalingTimeoutMinutes { get; set; } = 30;
    public int VerificationTimeoutMinutes { get; set; } = 5;
    public AzureDatabaseCapacityOptions Azure { get; set; } = new();
}

public sealed class AzureDatabaseCapacityOptions
{
    public bool Enabled { get; set; }
    public string CatalogueConnectionStringName { get; set; } = "TenantCatalogue";
    public string ManagementEndpoint { get; set; } = "https://management.azure.com";
    public string ApiVersion { get; set; } = "2023-08-01";
    public decimal BasicDailyGbp { get; set; } = 0.1533m;
    public decimal S0DailyGbp { get; set; } = 0.4613m;
    public decimal S1DailyGbp { get; set; } = 0.9226m;
    public decimal S2DailyGbp { get; set; } = 2.3066m;
    public string Region { get; set; } = "UK South";
    public string Currency { get; set; } = "GBP";
    public DateOnly RateEffectiveDate { get; set; } = new(2026, 12, 10);
}
