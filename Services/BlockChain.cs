namespace BlockChainP33;

public class BlockChain
{
    private const decimal BlockReward = 50m;
    private readonly HashingService _hashingService = new();
    private readonly MerkleService _merkleService = new();
    private readonly MiningService _miningService;

    public List<Block> Chain { get; } = new();
    public int Difficulty { get; private set; }
    public int MiningWorkers => _miningService.WorkerCount;

    public BlockChain(int difficulty = 4, int? miningWorkers = null)
    {
        if (difficulty is < 0 or > 64)
            throw new ArgumentOutOfRangeException(nameof(difficulty), "Difficulty must be between 0 and 64.");

        Difficulty = difficulty;
        _miningService = new MiningService(miningWorkers);

        var genesis = new Block
        {
            Index = 0,
            TimeStamp = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            PreviousHash = "0",
            Difficulty = difficulty
        };
        genesis.MerkleRoot = _merkleService.ComputeRoot(genesis.Transactions);
        _miningService.MineBlock(genesis, Difficulty);
        Chain.Add(genesis);
    }

    public Block MineBlock(IEnumerable<Transaction> transactions, string minerAddress, decimal reward = BlockReward)
    {
        if (string.IsNullOrWhiteSpace(minerAddress))
            throw new ArgumentException("Miner address is required.", nameof(minerAddress));

        var acceptedTransactions = transactions.ToList();
        var balances = GetBalances();
        foreach (var transaction in acceptedTransactions)
        {
            if (!transaction.HasValidSignature() || transaction.IsCoinbase || transaction.Amount <= 0 || transaction.Fee < 0 ||
                string.IsNullOrWhiteSpace(transaction.From) || string.IsNullOrWhiteSpace(transaction.To))
                throw new InvalidOperationException($"Transaction {transaction.Id} is invalid.");

            var required = transaction.Amount + transaction.Fee;
            balances.TryGetValue(transaction.From, out var available);
            if (available < required)
                throw new InvalidOperationException($"Insufficient balance for transaction {transaction.Id}.");

            balances[transaction.From] = available - required;
            balances.TryGetValue(transaction.To, out var recipientBalance);
            balances[transaction.To] = recipientBalance + transaction.Amount;
        }

        var totalFees = acceptedTransactions.Sum(transaction => transaction.Fee);
        var coinbaseTransaction = new Transaction
        {
            Id = $"cb-{Chain.Count}-{Guid.NewGuid():N}"[..13],
            To = minerAddress,
            Amount = reward + totalFees,
            IsCoinbase = true
        };

        var previousBlock = Chain[^1];
        var block = new Block
        {
            Index = previousBlock.Index + 1,
            TimeStamp = DateTime.UtcNow,
            PreviousHash = previousBlock.Hash,
            Transactions = acceptedTransactions,
            CoinbaseTransaction = coinbaseTransaction,
            MerkleRoot = _merkleService.ComputeRoot(acceptedTransactions),
            Difficulty = Difficulty
        };

        _miningService.MineBlock(block, Difficulty);
        Chain.Add(block);
        return block;
    }

    public Dictionary<string, decimal> GetBalances()
    {
        var balances = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in Chain)
        {
            foreach (var transaction in block.Transactions)
            {
                AddBalance(balances, transaction.From, -(transaction.Amount + transaction.Fee));
                AddBalance(balances, transaction.To, transaction.Amount);
            }

            if (block.CoinbaseTransaction is { } coinbase)
                AddBalance(balances, coinbase.To, coinbase.Amount);
        }

        return balances;
    }

    public EconomyAuditReport GetEconomyAudit(IEnumerable<string>? knownWalletAddresses = null)
    {
        var balances = GetBalances();
        if (knownWalletAddresses is not null)
        {
            foreach (var address in knownWalletAddresses.Where(address => !string.IsNullOrWhiteSpace(address)))
                balances.TryAdd(address, 0m);
        }

        var totalFees = Chain
            .SelectMany(block => block.Transactions)
            .Sum(transaction => transaction.Fee);

        var minedCoins = Chain
            .Where(block => block.CoinbaseTransaction is not null)
            .Sum(block => block.CoinbaseTransaction!.Amount - block.Transactions.Sum(transaction => transaction.Fee));

        var totalWalletBalances = balances.Values.Sum();
        return new EconomyAuditReport
        {
            WalletBalances = balances,
            TotalWalletBalances = totalWalletBalances,
            TotalFeesPaid = totalFees,
            TotalCoinsCreatedByMining = minedCoins,
            IsBalanced = totalWalletBalances == minedCoins
        };
    }

    public bool IsChainValid()
    {
        if (Chain.Count == 0)
            return false;

        var balances = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < Chain.Count; i++)
        {
            var block = Chain[i];
            if (block.Index != i ||
                block.Hash != _hashingService.ComputeBlockHash(block) ||
                block.MerkleRoot != _merkleService.ComputeRoot(block.Transactions) ||
                block.Difficulty is < 0 or > 64 ||
                !block.Hash.StartsWith(new string('0', block.Difficulty), StringComparison.Ordinal))
                return false;

            if (i == 0)
            {
                if (block.PreviousHash != "0" || block.Transactions.Count != 0 || block.CoinbaseTransaction is not null)
                    return false;
                continue;
            }

            if (block.PreviousHash != Chain[i - 1].Hash || block.CoinbaseTransaction is null)
                return false;

            var coinbase = block.CoinbaseTransaction;
            var fees = block.Transactions.Sum(transaction => transaction.Fee);
            var expectedCoinbase = BlockReward + fees;
            if (!coinbase.IsCoinbase || coinbase.Amount != expectedCoinbase || string.IsNullOrWhiteSpace(coinbase.To))
                return false;

            foreach (var transaction in block.Transactions)
            {
                if (!transaction.HasValidSignature() || transaction.IsCoinbase || transaction.Amount <= 0 || transaction.Fee < 0 ||
                    string.IsNullOrWhiteSpace(transaction.From) || string.IsNullOrWhiteSpace(transaction.To))
                    return false;

                balances.TryGetValue(transaction.From, out var available);
                if (available < transaction.Amount + transaction.Fee)
                    return false;

                AddBalance(balances, transaction.From, -(transaction.Amount + transaction.Fee));
                AddBalance(balances, transaction.To, transaction.Amount);
            }

            AddBalance(balances, coinbase.To, coinbase.Amount);
        }

        return true;
    }

    public bool TryAddBlock(Block block, out string reason)
    {
        lock (Chain)
        {
            if (block.Index < Chain.Count && Chain[block.Index].Hash == block.Hash)
            {
                reason = "Block is already in the chain.";
                return true;
            }

            if (block.Index != Chain.Count || block.PreviousHash != Chain[^1].Hash)
            {
                reason = "Block index or previous hash does not match the local chain.";
                return false;
            }

            Chain.Add(block);
            if (IsChainValid())
            {
                reason = string.Empty;
                return true;
            }

            Chain.RemoveAt(Chain.Count - 1);
            reason = "Block failed hash, proof-of-work, transaction, or balance validation.";
            return false;
        }
    }

    public void IncreaseDifficulty()
    {
        if (Difficulty >= 6)
            throw new InvalidOperationException("Difficulty is already at the demo limit (6). ");
        Difficulty++;
    }

    public bool VerifyTransactionInChain(string txId)
    {
        foreach (var block in Chain)
        {
            var transactionIndex = block.Transactions.FindIndex(transaction => transaction.Id == txId);
            if (transactionIndex == -1)
                continue;

            var proof = _merkleService.BuildProof(block.Transactions, transactionIndex);
            return _merkleService.VerifyProof(block.Transactions[transactionIndex], proof, block.MerkleRoot);
        }

        return false;
    }

    public List<MerkleProofStep>? GetTransactionProof(string txId)
    {
        foreach (var block in Chain)
        {
            var transactionIndex = block.Transactions.FindIndex(transaction => transaction.Id == txId);
            if (transactionIndex != -1)
                return _merkleService.BuildProof(block.Transactions, transactionIndex);
        }

        return null;
    }

    private static void AddBalance(Dictionary<string, decimal> balances, string address, decimal amount)
    {
        if (string.IsNullOrEmpty(address))
            return;

        balances.TryGetValue(address, out var current);
        balances[address] = current + amount;
    }
}
