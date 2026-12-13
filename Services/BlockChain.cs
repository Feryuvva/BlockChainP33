using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlockChainP33;

public class BlockChain
{
    private const decimal BlockReward = 50m;

    private static readonly DateTime GenesisTimestamp =
        new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly HashingService _hashingService = new();
    private readonly MerkleService _merkleService = new();
    private readonly MiningService _miningService;

    public List<Block> Chain { get; } = new();

    public int Difficulty { get; private set; }

    public int MiningWorkers => _miningService.WorkerCount;

    public BlockChain(int difficulty = 4, int? miningWorkers = null)
    {
        if (difficulty is < 0 or > 64)
        {
            throw new ArgumentOutOfRangeException(
                nameof(difficulty),
                "Difficulty must be between 0 and 64."
            );
        }

        Difficulty = difficulty;

        _miningService = new MiningService(miningWorkers);

        var genesis = CreateGenesisBlock(difficulty);

        Chain.Add(genesis);
    }

    // ============================================================
    // CREATE DETERMINISTIC GENESIS BLOCK
    // ============================================================

    private Block CreateGenesisBlock(int difficulty)
    {
        var genesis = new Block
        {
            Index = 0,
            TimeStamp = GenesisTimestamp,
            PreviousHash = "0",
            Difficulty = difficulty,
            Transactions = new List<Transaction>(),
            CoinbaseTransaction = null
        };

        genesis.MerkleRoot = _merkleService.ComputeRoot(
            genesis.Transactions
        );

        long nonce = 0;

        while (true)
        {
            genesis.Nonce = nonce;

            var hash = _hashingService.ComputeBlockHash(genesis);

            if (hash.StartsWith(
                    new string('0', difficulty),
                    StringComparison.Ordinal))
            {
                genesis.Hash = hash;
                break;
            }

            if (nonce == long.MaxValue)
            {
                throw new InvalidOperationException(
                    "Unable to find a valid Genesis nonce."
                );
            }

            nonce++;
        }

        return genesis;
    }

    // ============================================================
    // SAFE BLOCKCHAIN SNAPSHOT
    // ============================================================

    public List<Block> GetChainSnapshot()
    {
        lock (Chain)
        {
            var json = JsonSerializer.Serialize(Chain);

            return JsonSerializer.Deserialize<List<Block>>(json)
                   ?? new List<Block>();
        }
    }

    // ============================================================
    // CUMULATIVE PROOF OF WORK
    // ============================================================

    private static BigInteger GetChainWork(
        IEnumerable<Block> blocks)
    {
        BigInteger totalWork = BigInteger.Zero;

        foreach (var block in blocks)
        {
            if (block is null ||
                block.Difficulty is < 0 or > 64)
            {
                return BigInteger.Zero;
            }

            // Every additional hexadecimal leading zero
            // multiplies expected mining work by 16.
            totalWork += BigInteger.One <<
                         (block.Difficulty * 4);
        }

        return totalWork;
    }

    // ============================================================
    // DETERMINISTIC CHAIN COMPARISON
    // ============================================================

    public static int CompareChainPreference(
        IReadOnlyList<Block> candidate,
        IReadOnlyList<Block> current)
    {
        if (candidate is null)
            throw new ArgumentNullException(nameof(candidate));

        if (current is null)
            throw new ArgumentNullException(nameof(current));

        var candidateWork = GetChainWork(candidate);
        var currentWork = GetChainWork(current);

        int workComparison = candidateWork.CompareTo(currentWork);

        if (workComparison != 0)
            return workComparison;

        // Equal cumulative work:
        // the chain with the lexicographically smaller hash
        // at the latest differing height wins.
        //
        // This gives every node the same deterministic decision.

        int commonLength = Math.Min(
            candidate.Count,
            current.Count
        );

        for (int i = commonLength - 1; i >= 0; i--)
        {
            var candidateHash = candidate[i]?.Hash ?? "";
            var currentHash = current[i]?.Hash ?? "";

            int hashComparison = string.Compare(
                currentHash,
                candidateHash,
                StringComparison.OrdinalIgnoreCase
            );

            if (hashComparison != 0)
                return hashComparison;
        }

        // Normally equal work with one chain being a strict
        // prefix of another cannot happen because every block
        // contributes positive work. Keep a deterministic fallback.

        return candidate.Count.CompareTo(current.Count);
    }

    // ============================================================
    // SYNCHRONIZE BLOCKCHAIN / REORGANIZE FOR A BETTER CHAIN
    // ============================================================

    public bool TrySynchronizeChain(
        IEnumerable<Block> receivedBlocks,
        int receivedDifficulty,
        out string reason)
    {
        reason = string.Empty;

        if (receivedBlocks is null)
        {
            reason = "Received chain is null.";
            return false;
        }

        if (receivedDifficulty is < 0 or > 64)
        {
            reason = "Invalid received difficulty.";
            return false;
        }

        List<Block> candidate;

        try
        {
            var json = JsonSerializer.Serialize(receivedBlocks);

            candidate =
                JsonSerializer.Deserialize<List<Block>>(json)
                ?? new List<Block>();

            if (candidate.Count == 0 ||
                candidate.Any(block => block is null))
            {
                reason =
                    "Received chain is empty or contains null blocks.";

                return false;
            }
        }
        catch (Exception exception)
        {
            reason =
                $"Cannot read received chain: {exception.Message}";

            return false;
        }

        lock (Chain)
        {
            if (Chain.Count == 0)
            {
                reason = "Local blockchain is empty.";
                return false;
            }

            // Every node must use exactly the same Genesis block.
            // Other blocks are allowed to belong to a different branch.

            if (!string.Equals(
                    candidate[0].Hash,
                    Chain[0].Hash,
                    StringComparison.OrdinalIgnoreCase))
            {
                reason = "Genesis block does not match.";
                return false;
            }

            var originalChain = Chain.ToList();
            var originalDifficulty = Difficulty;

            // Temporarily install the candidate so that the existing
            // full-chain validator can validate it.
            //
            // Chain is locked during this operation, so other operations
            // using the same lock cannot observe this temporary state.

            try
            {
                Chain.Clear();
                Chain.AddRange(candidate);

                if (!IsChainValid())
                {
                    Chain.Clear();
                    Chain.AddRange(originalChain);

                    Difficulty = originalDifficulty;

                    reason =
                        "Received blockchain failed full validation.";

                    return false;
                }

                // The candidate is valid. Now compare its accumulated
                // Proof-of-Work with our current chain.

                int comparison = CompareChainPreference(
                    candidate,
                    originalChain
                );

                if (comparison <= 0)
                {
                    Chain.Clear();
                    Chain.AddRange(originalChain);

                    Difficulty = originalDifficulty;

                    reason = comparison == 0
                        ? "Received chain has the same work and same preference."
                        : "Received chain has less cumulative work or loses the tie-break.";

                    return false;
                }

                // Candidate wins. Keep the new chain.

                Difficulty = receivedDifficulty;

                reason =
                    $"Blockchain reorganized successfully. " +
                    $"Old blocks: {originalChain.Count}, " +
                    $"new blocks: {Chain.Count}.";

                return true;
            }
            catch (Exception exception)
            {
                Chain.Clear();
                Chain.AddRange(originalChain);

                Difficulty = originalDifficulty;

                reason =
                    $"Chain synchronization failed: {exception.Message}";

                return false;
            }
        }
    }

    // ============================================================
    // RESTORE BLOCKCHAIN
    // ============================================================

    public bool TryRestoreChain(
        IEnumerable<Block> savedBlocks,
        int savedDifficulty,
        out string reason)
    {
        reason = string.Empty;

        if (savedBlocks is null)
        {
            reason = "Saved blockchain is null.";
            return false;
        }

        if (savedDifficulty is < 0 or > 64)
        {
            reason = "Invalid saved mining difficulty.";
            return false;
        }

        List<Block> candidate;

        try
        {
            var json = JsonSerializer.Serialize(savedBlocks);

            candidate =
                JsonSerializer.Deserialize<List<Block>>(json)
                ?? new List<Block>();

            if (candidate.Count == 0 ||
                candidate.Any(block => block is null))
            {
                reason =
                    "Saved blockchain is empty or contains null blocks.";

                return false;
            }
        }
        catch (Exception exception)
        {
            reason =
                $"Cannot read saved blockchain: {exception.Message}";

            return false;
        }

        lock (Chain)
        {
            var originalChain = Chain.ToList();
            var originalDifficulty = Difficulty;

            try
            {
                Chain.Clear();
                Chain.AddRange(candidate);

                if (!IsChainValid())
                {
                    throw new InvalidDataException(
                        "Saved blockchain failed validation."
                    );
                }

                Difficulty = savedDifficulty;

                reason = "Blockchain successfully restored.";

                return true;
            }
            catch (Exception exception)
            {
                Chain.Clear();
                Chain.AddRange(originalChain);

                Difficulty = originalDifficulty;

                reason = exception.Message;

                return false;
            }
        }
    }

    // ============================================================
    // MINE BLOCK
    // ============================================================

    public Block MineBlock(
        IEnumerable<Transaction> transactions,
        string minerAddress,
        decimal reward = BlockReward)
    {
        if (transactions is null)
        {
            throw new ArgumentNullException(nameof(transactions));
        }

        if (string.IsNullOrWhiteSpace(minerAddress))
        {
            throw new ArgumentException(
                "Miner address is required.",
                nameof(minerAddress)
            );
        }

        if (reward < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(reward));
        }

        lock (Chain)
        {
            if (Chain.Count == 0)
            {
                throw new InvalidOperationException(
                    "Blockchain is empty."
                );
            }

            if (!IsChainValid())
            {
                throw new InvalidOperationException(
                    "Cannot mine on an invalid blockchain."
                );
            }

            var acceptedTransactions = transactions.ToList();

            var balances = GetBalances();

            var transactionIds = GetConfirmedTransactionIds();

            foreach (var transaction in acceptedTransactions)
            {
                if (transaction is null ||
                    string.IsNullOrWhiteSpace(transaction.Id) ||
                    !transactionIds.Add(transaction.Id) ||
                    !transaction.HasValidSignature() ||
                    transaction.IsCoinbase ||
                    transaction.Amount <= 0 ||
                    transaction.Fee < 0 ||
                    string.IsNullOrWhiteSpace(transaction.From) ||
                    string.IsNullOrWhiteSpace(transaction.To))
                {
                    throw new InvalidOperationException(
                        $"Transaction {transaction?.Id ?? "unknown"} is invalid or already confirmed."
                    );
                }

                decimal required;

                try
                {
                    required = checked(
                        transaction.Amount + transaction.Fee
                    );
                }
                catch (OverflowException)
                {
                    throw new InvalidOperationException(
                        $"Transaction {transaction.Id} has an invalid amount."
                    );
                }

                balances.TryGetValue(
                    transaction.From,
                    out var available
                );

                if (available < required)
                {
                    throw new InvalidOperationException(
                        $"Insufficient balance for transaction {transaction.Id}."
                    );
                }

                balances[transaction.From] = available - required;

                balances.TryGetValue(
                    transaction.To,
                    out var recipientBalance
                );

                balances[transaction.To] = checked(
                    recipientBalance + transaction.Amount
                );
            }

            decimal totalFees = 0m;

            foreach (var transaction in acceptedTransactions)
            {
                totalFees = checked(
                    totalFees + transaction.Fee
                );
            }

            var coinbaseAmount = checked(
                reward + totalFees
            );

            var coinbaseTransaction = new Transaction
            {
                Id = $"cb-{Chain.Count}-{Guid.NewGuid():N}"[..13],
                To = minerAddress,
                Amount = coinbaseAmount,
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
                MerkleRoot = _merkleService.ComputeRoot(
                    acceptedTransactions
                ),
                Difficulty = Difficulty
            };

            _miningService.MineBlock(
                block,
                Difficulty
            );

            Chain.Add(block);

            return block;
        }
    }

    // ============================================================
    // GET CONFIRMED TRANSACTION IDS
    // ============================================================

    public HashSet<string> GetConfirmedTransactionIds()
    {
        lock (Chain)
        {
            var result = new HashSet<string>(
                StringComparer.Ordinal
            );

            foreach (var block in Chain)
            {
                if (block.Transactions is null)
                    continue;

                foreach (var transaction in block.Transactions)
                {
                    if (transaction is not null &&
                        !string.IsNullOrWhiteSpace(transaction.Id))
                    {
                        result.Add(transaction.Id);
                    }
                }
            }

            return result;
        }
    }

    // ============================================================
    // GET BALANCES
    // ============================================================

    public Dictionary<string, decimal> GetBalances()
    {
        lock (Chain)
        {
            var balances = new Dictionary<string, decimal>(
                StringComparer.OrdinalIgnoreCase
            );

            foreach (var block in Chain)
            {
                foreach (var transaction in block.Transactions)
                {
                    AddBalance(
                        balances,
                        transaction.From,
                        -(transaction.Amount + transaction.Fee)
                    );

                    AddBalance(
                        balances,
                        transaction.To,
                        transaction.Amount
                    );
                }

                if (block.CoinbaseTransaction is { } coinbase)
                {
                    AddBalance(
                        balances,
                        coinbase.To,
                        coinbase.Amount
                    );
                }
            }

            return balances;
        }
    }

    // ============================================================
    // ECONOMY AUDIT
    // ============================================================

    public EconomyAuditReport GetEconomyAudit(
        IEnumerable<string>? knownWalletAddresses = null)
    {
        var balances = GetBalances();

        if (knownWalletAddresses is not null)
        {
            foreach (var address in knownWalletAddresses.Where(
                         address => !string.IsNullOrWhiteSpace(address)))
            {
                balances.TryAdd(address, 0m);
            }
        }

        decimal totalFees = 0m;
        decimal minedCoins = 0m;

        lock (Chain)
        {
            foreach (var block in Chain)
            {
                foreach (var transaction in block.Transactions)
                {
                    totalFees = checked(
                        totalFees + transaction.Fee
                    );
                }

                if (block.CoinbaseTransaction is not null)
                {
                    decimal blockFees = 0m;

                    foreach (var transaction in block.Transactions)
                    {
                        blockFees = checked(
                            blockFees + transaction.Fee
                        );
                    }

                    minedCoins = checked(
                        minedCoins +
                        block.CoinbaseTransaction.Amount -
                        blockFees
                    );
                }
            }
        }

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

    // ============================================================
    // VALIDATE BLOCKCHAIN
    // ============================================================

    public bool IsChainValid()
    {
        lock (Chain)
        {
            try
            {
                if (Chain.Count == 0)
                    return false;

                var balances = new Dictionary<string, decimal>(
                    StringComparer.OrdinalIgnoreCase
                );

                var transactionIds = new HashSet<string>(
                    StringComparer.Ordinal
                );

                var coinbaseIds = new HashSet<string>(
                    StringComparer.Ordinal
                );

                for (var i = 0; i < Chain.Count; i++)
                {
                    var block = Chain[i];

                    if (block is null ||
                        block.Transactions is null ||
                        block.Index != i ||
                        string.IsNullOrWhiteSpace(block.Hash) ||
                        string.IsNullOrWhiteSpace(block.MerkleRoot) &&
                        block.Transactions.Count > 0 ||
                        block.Hash != _hashingService.ComputeBlockHash(block) ||
                        block.MerkleRoot != _merkleService.ComputeRoot(block.Transactions) ||
                        block.Difficulty is < 0 or > 64 ||
                        !block.Hash.StartsWith(
                            new string('0', block.Difficulty),
                            StringComparison.Ordinal
                        ))
                    {
                        return false;
                    }

                    // GENESIS VALIDATION

                    if (i == 0)
                    {
                        if (block.TimeStamp != GenesisTimestamp ||
                            block.PreviousHash != "0" ||
                            block.Transactions.Count != 0 ||
                            block.CoinbaseTransaction is not null)
                        {
                            return false;
                        }

                        var expectedGenesis = CreateGenesisBlock(
                            block.Difficulty
                        );

                        if (block.Nonce != expectedGenesis.Nonce ||
                            block.Hash != expectedGenesis.Hash ||
                            block.MerkleRoot != expectedGenesis.MerkleRoot)
                        {
                            return false;
                        }

                        continue;
                    }

                    // PREVIOUS BLOCK

                    if (block.PreviousHash != Chain[i - 1].Hash ||
                        block.CoinbaseTransaction is null)
                    {
                        return false;
                    }

                    // COINBASE VALIDATION

                    var coinbase = block.CoinbaseTransaction;

                    if (!coinbase.IsCoinbase ||
                        string.IsNullOrWhiteSpace(coinbase.Id) ||
                        string.IsNullOrWhiteSpace(coinbase.To) ||
                        coinbase.Amount < 0 ||
                        coinbase.Fee != 0 ||
                        !string.IsNullOrWhiteSpace(coinbase.From) ||
                        !string.IsNullOrWhiteSpace(coinbase.PublicKey) ||
                        !string.IsNullOrWhiteSpace(coinbase.Signature) ||
                        !coinbaseIds.Add(coinbase.Id) ||
                        transactionIds.Contains(coinbase.Id))
                    {
                        return false;
                    }

                    decimal fees = 0m;

                    // TRANSACTION VALIDATION

                    foreach (var transaction in block.Transactions)
                    {
                        if (transaction is null ||
                            string.IsNullOrWhiteSpace(transaction.Id) ||
                            !transactionIds.Add(transaction.Id) ||
                            coinbaseIds.Contains(transaction.Id) ||
                            !transaction.HasValidSignature() ||
                            transaction.IsCoinbase ||
                            transaction.Amount <= 0 ||
                            transaction.Fee < 0 ||
                            string.IsNullOrWhiteSpace(transaction.From) ||
                            string.IsNullOrWhiteSpace(transaction.To))
                        {
                            return false;
                        }

                        decimal required;

                        try
                        {
                            required = checked(
                                transaction.Amount + transaction.Fee
                            );

                            fees = checked(
                                fees + transaction.Fee
                            );
                        }
                        catch (OverflowException)
                        {
                            return false;
                        }

                        balances.TryGetValue(
                            transaction.From,
                            out var available
                        );

                        if (available < required)
                            return false;

                        AddBalance(
                            balances,
                            transaction.From,
                            -required
                        );

                        AddBalance(
                            balances,
                            transaction.To,
                            transaction.Amount
                        );
                    }

                    decimal expectedCoinbase;

                    try
                    {
                        expectedCoinbase = checked(
                            BlockReward + fees
                        );
                    }
                    catch (OverflowException)
                    {
                        return false;
                    }

                    if (coinbase.Amount != expectedCoinbase)
                        return false;

                    AddBalance(
                        balances,
                        coinbase.To,
                        coinbase.Amount
                    );
                }

                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    // ============================================================
    // ADD RECEIVED BLOCK
    // ============================================================

    public bool TryAddBlock(Block block, out string reason)
    {
        lock (Chain)
        {
            if (block is null)
            {
                reason = "Block is null.";
                return false;
            }

            if (Chain.Count == 0)
            {
                reason = "Local blockchain is empty.";
                return false;
            }

            if (block.Index < Chain.Count &&
                block.Index >= 0 &&
                Chain[block.Index].Hash == block.Hash)
            {
                reason = "Block is already in the chain.";
                return true;
            }

            if (block.Index != Chain.Count ||
                block.PreviousHash != Chain[^1].Hash)
            {
                reason =
                    "Block index or previous hash does not match the local chain.";

                return false;
            }

            Chain.Add(block);

            if (IsChainValid())
            {
                reason = string.Empty;
                return true;
            }

            Chain.RemoveAt(Chain.Count - 1);

            reason =
                "Block failed hash, proof-of-work, transaction, or balance validation.";

            return false;
        }
    }

    // ============================================================
    // INCREASE DIFFICULTY
    // ============================================================

    public void IncreaseDifficulty()
    {
        lock (Chain)
        {
            if (Difficulty >= 6)
            {
                throw new InvalidOperationException(
                    "Difficulty is already at the demo limit (6)."
                );
            }

            Difficulty++;
        }
    }

    // ============================================================
    // VERIFY TRANSACTION MERKLE PROOF
    // ============================================================

    public bool VerifyTransactionInChain(string txId)
    {
        if (string.IsNullOrWhiteSpace(txId))
            return false;

        lock (Chain)
        {
            foreach (var block in Chain)
            {
                var transactionIndex = block.Transactions.FindIndex(
                    transaction => transaction.Id == txId
                );

                if (transactionIndex == -1)
                    continue;

                var proof = _merkleService.BuildProof(
                    block.Transactions,
                    transactionIndex
                );

                return _merkleService.VerifyProof(
                    block.Transactions[transactionIndex],
                    proof,
                    block.MerkleRoot
                );
            }

            return false;
        }
    }

    // ============================================================
    // GET TRANSACTION MERKLE PROOF
    // ============================================================

    public List<MerkleProofStep>? GetTransactionProof(string txId)
    {
        if (string.IsNullOrWhiteSpace(txId))
            return null;

        lock (Chain)
        {
            foreach (var block in Chain)
            {
                var transactionIndex = block.Transactions.FindIndex(
                    transaction => transaction.Id == txId
                );

                if (transactionIndex != -1)
                {
                    return _merkleService.BuildProof(
                        block.Transactions,
                        transactionIndex
                    );
                }
            }

            return null;
        }
    }

    // ============================================================
    // ADD BALANCE HELPER
    // ============================================================

    private static void AddBalance(
        Dictionary<string, decimal> balances,
        string address,
        decimal amount)
    {
        if (string.IsNullOrWhiteSpace(address))
            return;

        balances.TryGetValue(
            address,
            out var current
        );

        balances[address] = checked(
            current + amount
        );
    }
}