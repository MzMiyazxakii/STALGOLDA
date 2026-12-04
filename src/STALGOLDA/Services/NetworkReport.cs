namespace STALGOLDA.Services;

public sealed class NetworkReport
{
    public string? AdapterName { get; init; }
    public string? Gateway { get; init; }
    public double? GatewayLatencyMs { get; init; }
    public string? BestServerName { get; init; }
    public string? BestServerIp { get; init; }
    public double? BestServerLatencyMs { get; init; }
    public List<string> ServerResults { get; init; } = [];
    public string? GameExecutablePath { get; init; }
    public int BlockedServerCount { get; init; }
    public bool FirewallApplied { get; init; }
}