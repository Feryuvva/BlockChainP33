namespace BlockChainP33;

public class TransactionPool
{
    private readonly List<Transaction> _transactions = new();
    public IReadOnlyList<Transaction> Transactions => _transactions;

    public bool TryAdd(Transaction transaction, IReadOnlyDictionary<string, decimal> chainBalances, out decimal availableBalance)
    {
        var projected = new Dictionary<string, decimal>(chainBalances, StringComparer.OrdinalIgnoreCase);
        foreach (var pending in _transactions)
            ApplyTransfer(projected, pending);

        projected.TryGetValue(transaction.From, out availableBalance);
        if (!transaction.HasValidSignature() || transaction.Amount <= 0 || transaction.Fee < 0 ||
            string.IsNullOrWhiteSpace(transaction.From) || string.IsNullOrWhiteSpace(transaction.To) ||
            availableBalance < transaction.Amount + transaction.Fee)
            return false;

        ApplyTransfer(projected, transaction);
        _transactions.Add(transaction);
        return true;
    }

    public List<Transaction> Take(int maxCount)
    {
        var selected = _transactions.Take(maxCount).ToList();
        _transactions.RemoveRange(0, selected.Count);
        return selected;
    }

    private static void ApplyTransfer(Dictionary<string, decimal> balances, Transaction transaction)
    {
        balances.TryGetValue(transaction.From, out var senderBalance);
        balances[transaction.From] = senderBalance - transaction.Amount - transaction.Fee;
        balances.TryGetValue(transaction.To, out var recipientBalance);
        balances[transaction.To] = recipientBalance + transaction.Amount;
    }
}
