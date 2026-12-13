
namespace BlockChainP33;

public sealed class TransactionPool
{
    private readonly List<Transaction> _transactions = new();
    private readonly object _lock = new();

    public IReadOnlyList<Transaction> Transactions
    {
        get
        {
            lock (_lock)
                return _transactions.ToList();
        }
    }

    public bool TryAdd(
        Transaction transaction,
        IReadOnlyDictionary<string, decimal> chainBalances,
        out decimal availableBalance)
    {
        ArgumentNullException.ThrowIfNull(chainBalances);

        lock (_lock)
        {
            return TryAddLocked(
                transaction,
                chainBalances,
                out availableBalance
            );
        }
    }

    private bool TryAddLocked(
        Transaction transaction,
        IReadOnlyDictionary<string, decimal> chainBalances,
        out decimal availableBalance)
    {
        availableBalance = 0;

        if (transaction is null ||
            string.IsNullOrWhiteSpace(transaction.Id) ||
            string.IsNullOrWhiteSpace(transaction.From) ||
            string.IsNullOrWhiteSpace(transaction.To))
        {
            return false;
        }

        if (_transactions.Any(item =>
                string.Equals(
                    item.Id,
                    transaction.Id,
                    StringComparison.Ordinal)))
        {
            return false;
        }

        if (!transaction.HasValidSignature() ||
            transaction.IsCoinbase ||
            transaction.Amount <= 0 ||
            transaction.Fee < 0)
        {
            return false;
        }

        var projected = new Dictionary<string, decimal>(
            chainBalances,
            StringComparer.OrdinalIgnoreCase
        );

        try
        {
            foreach (var pending in _transactions)
                ApplyTransfer(projected, pending);

            projected.TryGetValue(
                transaction.From,
                out availableBalance
            );

            decimal required = checked(
                transaction.Amount + transaction.Fee
            );

            if (availableBalance < required)
                return false;

            ApplyTransfer(projected, transaction);

            _transactions.Add(transaction);

            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public List<Transaction> Take(int maxCount)
    {
        if (maxCount <= 0)
            return new List<Transaction>();

        lock (_lock)
        {
            int count = Math.Min(maxCount, _transactions.Count);

            var selected = _transactions
                .Take(count)
                .ToList();

            _transactions.RemoveRange(0, count);

            return selected;
        }
    }

    public List<Transaction> Restore(
        IEnumerable<Transaction> savedTransactions,
        IReadOnlyDictionary<string, decimal> chainBalances,
        IEnumerable<string>? confirmedTransactionIds = null)
    {
        ArgumentNullException.ThrowIfNull(savedTransactions);
        ArgumentNullException.ThrowIfNull(chainBalances);

        var saved = savedTransactions.ToList();

        var confirmedIds = new HashSet<string>(
            confirmedTransactionIds ?? Enumerable.Empty<string>(),
            StringComparer.Ordinal
        );

        lock (_lock)
        {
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

                if (!TryAddLocked(
                        transaction,
                        chainBalances,
                        out _))
                {
                    rejected.Add(transaction);
                }
            }

            return rejected;
        }
    }

    public List<Transaction> Revalidate(
        IReadOnlyDictionary<string, decimal> chainBalances,
        IEnumerable<string>? confirmedTransactionIds = null)
    {
        ArgumentNullException.ThrowIfNull(chainBalances);

        List<Transaction> current;

        lock (_lock)
            current = _transactions.ToList();

        return Restore(
            current,
            chainBalances,
            confirmedTransactionIds
        );
    }

    private static void ApplyTransfer(
        Dictionary<string, decimal> balances,
        Transaction transaction)
    {
        balances.TryGetValue(
            transaction.From,
            out var senderBalance
        );

        balances[transaction.From] = checked(
            senderBalance - transaction.Amount - transaction.Fee
        );

        balances.TryGetValue(
            transaction.To,
            out var recipientBalance
        );

        balances[transaction.To] = checked(
            recipientBalance + transaction.Amount
        );
    }
}
