using System.Security.Cryptography;
using System.Text;

namespace BlockChainP33;

public class HashingService
{
    public string ComputeBlockHash(Block block, long? nonce = null)
    {
        var transactions = string.Join("\n", block.Transactions.Select(tx => tx.ToCanonicalString()));
        var coinbase = block.CoinbaseTransaction?.ToCanonicalString() ?? string.Empty;
        var blockData = $"{block.Index}|{block.TimeStamp.Ticks}|{block.PreviousHash}|{block.MerkleRoot}|{block.Difficulty}|{nonce ?? block.Nonce}|{coinbase}|{transactions}";
        var bytes = Encoding.UTF8.GetBytes(blockData);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
