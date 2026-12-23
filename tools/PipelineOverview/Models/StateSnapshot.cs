namespace PipelineOverview.Models;

public record StateSnapshot(
    string? CapturedAtUtc,
    RolloutStatus? CatalogRollout,
    WorkloadStatus? OrdersDeployment,
    WorkloadStatus? PostgresStatefulSet,
    List<TraefikWeight>? TraefikWeights,
    List<ErrorRate>? ErrorRates,
    List<VersionRequestRate>? CatalogRequestRateByVersion);

public record RolloutStatus(
    string? Phase,
    int? Replicas,
    int? ReadyReplicas,
    int? UpdatedReplicas,
    int? CurrentStepIndex,
    int? TotalSteps,
    string? StableRevisionHash,
    string? CurrentRevisionHash);

public record WorkloadStatus(int? Replicas, int? ReadyReplicas);

public record TraefikWeight(string? Service, int? WeightPercent);

public record ErrorRate(string? Target, double? Value);

public record VersionRequestRate(string? Label, double? Value);
