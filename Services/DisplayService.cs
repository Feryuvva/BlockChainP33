namespace BlockChainP33;

public class DisplayService
{
    public void DisplayChain(BlockChain blockChain)
    {
        Console.WriteLine("\n========== BLOCKCHAIN ==========");
        foreach (var block in blockChain.Chain)
        {
            Console.WriteLine($"\n--- Block {block.Index} ---");
            Console.WriteLine($"Timestamp: {block.TimeStamp:yyyy-MM-dd HH:mm:ss} UTC");
            Console.WriteLine($"PreviousHash: {block.PreviousHash}");
            Console.WriteLine($"Hash: {block.Hash}");
            Console.WriteLine($"MerkleRoot: {block.MerkleRoot}");
            Console.WriteLine($"Nonce: {block.Nonce} | Difficulty: {blockChain.Difficulty} | Mining: {block.MiningDuration.TotalSeconds:F4}s");
            Console.WriteLine($"Coinbase: {(block.CoinbaseTransaction is null ? "none" : $"{block.CoinbaseTransaction.To} +{block.CoinbaseTransaction.Amount:F2}")}");
            Console.WriteLine($"Transactions ({block.Transactions.Count}):");

            foreach (var transaction in block.Transactions)
            {
                Console.WriteLine($"  {transaction.Id}: {transaction.From} -> {transaction.To}: {transaction.Amount:F2} (fee {transaction.Fee:F2})");
            }
        }
        Console.WriteLine("================================\n");
    }

    public void DisplayBalances(IReadOnlyDictionary<string, decimal> balances)
    {
        Console.WriteLine("Balances:");
        foreach (var (address, amount) in balances.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"  {address}: {amount:F2} coins");
    }
}
