namespace BlockChainP33;

public sealed class NodeState
{
    public int Version { get; set; } = 1;

    public int Difficulty { get; set; } = 1;

    public List<Block> Chain { get; set; } = new();

    public List<Transaction> Mempool { get; set; } = new();

    public List<StoredWallet> Wallets { get; set; } = new();

    public string? ActiveWalletAddress { get; set; }

    public List<PeerNode> Peers { get; set; } = new();
}

public sealed class StoredWallet
{
    public string Name { get; set; } = string.Empty;

    public string PrivateKey { get; set; } = string.Empty;
}