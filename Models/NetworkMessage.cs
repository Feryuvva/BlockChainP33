
namespace BlockChainP33;

public sealed class NetworkMessage
{
    public string Type { get; set; } = string.Empty;
    public System.Text.Json.JsonElement Data { get; set; }
}

public sealed class PeerNode
{
    public string Ip { get; init; } = string.Empty;
    public int Port { get; init; }
    public bool IsOnline { get; set; }
    public double? LatencyMilliseconds { get; set; }
}

public sealed class ChainPayload
{
    public int Difficulty { get; set; }
    public List<Block> Blocks { get; set; } = new();
}
