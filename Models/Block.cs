namespace BlockChainP33;

public class Block
{
    public int Index { get; set; }
    public DateTime TimeStamp { get; set; }
    public string PreviousHash { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
    public long Nonce { get; set; }
    public int Difficulty { get; set; }
    public List<Transaction> Transactions { get; set; } = new();
    public Transaction? CoinbaseTransaction { get; set; }
    public string MerkleRoot { get; set; } = string.Empty;
    public TimeSpan MiningDuration { get; set; }
}
