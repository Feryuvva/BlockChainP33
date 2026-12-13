namespace BlockChainP33;

public class TransactionPool
{
    private readonly List<Transaction> _transactions = new();

    public IReadOnlyList<Transaction> Transactions => _transactions;

    public bool TryAdd(
        Transaction transaction,
        IReadOnlyDictionary<string, decimal> chainBalances,
        out decimal availableBalance)
    {
        availableBalance = 0;

        if (transaction is null ||
            string.IsNullOrWhiteSpace(transaction.Id))
            return false;

        if (_transactions.Any(item => item.Id == transaction.Id))
            return false;

        var projected = new Dictionary<string, decimal>(
            chainBalances,
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var pending in _transactions)
            ApplyTransfer(projected, pending);

        projected.TryGetValue(transaction.From, out availableBalance);

        if (!transaction.HasValidSignature() ||
            transaction.IsCoinbase ||
            transaction.Amount <= 0 ||
            transaction.Fee < 0 ||
            string.IsNullOrWhiteSpace(transaction.From) ||
            string.IsNullOrWhiteSpace(transaction.To) ||
            availableBalance < transaction.Amount + transaction.Fee)
        {
            return false;
        }

        ApplyTransfer(projected, transaction);

        _transactions.Add(transaction);

        return true;
    }

    public List<Transaction> Take(int maxCount)
    {
        var selected = _transactions
            .Take(maxCount)
            .ToList();

        _transactions.RemoveRange(0, selected.Count);

        return selected;
    }

    public List<Transaction> Restore(
        IEnumerable<Transaction> savedTransactions,
        IReadOnlyDictionary<string, decimal> chainBalances,
        IEnumerable<string>? confirmedTransactionIds = null)
    {
        var saved = savedTransactions.ToList();

        var confirmedIds = new HashSet<string>(
            confirmedTransactionIds ?? Enumerable.Empty<string>(),
            StringComparer.Ordinal
        );

        _transactions.Clear();

        var rejected = new List<Transaction>();

        var restoredIds = new HashSet<string>(
            StringComparer.Ordinal
        );

        foreach (var transaction in saved)
        {
            if (transaction is null ||
                string.IsNullOrWhiteSpace(transaction.Id) ||
                confirmedIds.Contains(transaction.Id) ||
                !restoredIds.Add(transaction.Id))
            {
                if (transaction is not null)
                    rejected.Add(transaction);

                continue;
            }

            if (!TryAdd(transaction, chainBalances, out _))
                rejected.Add(transaction);
        }

        return rejected;
    }

    public List<Transaction> Revalidate(
        IReadOnlyDictionary<string, decimal> chainBalances,
        IEnumerable<string>? confirmedTransactionIds = null)
    {
        return Restore(
            _transactions.ToList(),
            chainBalances,
            confirmedTransactionIds
        );
    }

    private static void ApplyTransfer(
        Dictionary<string, decimal> balances,
        Transaction transaction)
    {
        balances.TryGetValue(transaction.From, out var senderBalance);

        balances[transaction.From] =
            senderBalance - transaction.Amount - transaction.Fee;

        balances.TryGetValue(transaction.To, out var recipientBalance);

        balances[transaction.To] =
            recipientBalance + transaction.Amount;
    }
}