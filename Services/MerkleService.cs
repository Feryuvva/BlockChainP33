using System.Security.Cryptography;
using System.Text;

namespace BlockChainP33;

public sealed record MerkleProofStep(string SiblingHash, bool SiblingIsLeft);

public class MerkleService
{
    public string ComputeRoot(IReadOnlyList<Transaction> transactions)
    {
        var levels = GetTreeLevels(transactions);
        return levels.Count == 0 ? string.Empty : levels[^1][0];
    }

    public IReadOnlyList<IReadOnlyList<string>> GetTreeLevels(IReadOnlyList<Transaction> transactions)
    {
        if (transactions.Count == 0)
            return Array.Empty<IReadOnlyList<string>>();

        var levels = new List<IReadOnlyList<string>>
        {
            transactions.Select(transaction => Hash(transaction.ToCanonicalString())).ToList()
        };

        while (levels[^1].Count > 1)
        {
            var current = levels[^1];
            var next = new List<string>((current.Count + 1) / 2);
            for (var i = 0; i < current.Count; i += 2)
            {
                var left = current[i];
                var right = i + 1 < current.Count ? current[i + 1] : left;
                next.Add(Hash(left + right));
            }
            levels.Add(next);
        }

        return levels;
    }

    public List<MerkleProofStep> BuildProof(IReadOnlyList<Transaction> transactions, int transactionIndex)
    {
        if (transactionIndex < 0 || transactionIndex >= transactions.Count)
            throw new ArgumentOutOfRangeException(nameof(transactionIndex));

        var proof = new List<MerkleProofStep>();
        var levels = GetTreeLevels(transactions);
        var index = transactionIndex;

        for (var level = 0; level < levels.Count - 1; level++)
        {
            var nodes = levels[level];
            var siblingIndex = index % 2 == 0 ? index + 1 : index - 1;
            if (siblingIndex >= nodes.Count)
                siblingIndex = index; // Для непарного останнього вузла сусідом є він сам.

            proof.Add(new MerkleProofStep(nodes[siblingIndex], SiblingIsLeft: index % 2 == 1));
            index /= 2;
        }

        return proof;
    }

    public bool VerifyProof(Transaction transaction, IEnumerable<MerkleProofStep> proof, string expectedRoot)
    {
        var currentHash = Hash(transaction.ToCanonicalString());
        foreach (var step in proof)
        {
            currentHash = step.SiblingIsLeft
                ? Hash(step.SiblingHash + currentHash)
                : Hash(currentHash + step.SiblingHash);
        }

        return string.Equals(currentHash, expectedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }
}
