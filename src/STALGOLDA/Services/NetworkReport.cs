namespace STALGOLDA.Services;
public sealed class NetworkReport
{
    public string? AdapterName { get; init; }
    public string? Gateway { get; init; }
    public double? GatewayLatencyMs { get; init; }
    public List<string> GameEndpoints { get; init; } = [];
    public List<string> GameUdpSockets { get; init; } = [];
    public List<string> TunnelCandidates { get; init; } = [];
    public bool ChangesApplied { get; set; }
}