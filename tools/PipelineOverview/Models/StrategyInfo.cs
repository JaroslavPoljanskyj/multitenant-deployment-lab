namespace PipelineOverview.Models;

public record StrategyInfo(
    string Name,
    string Mechanism,
    string Parameters,
    string RollbackMechanism);
