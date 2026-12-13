using System.Globalization;
using System.Net;
using BlockChainP33;

// ============================================================
// CONFIGURATION
// ============================================================

const int initialDifficulty = 1;
const int maximumTransactionsPerBlock = 4;

var miningWorkers = Math.Min(Environment.ProcessorCount, 4);

Console.WriteLine("========================================");
Console.WriteLine("       BLOCKCHAIN P33 NODE");
Console.WriteLine("========================================");

Console.Write("Enter this node's port: ");

if (!int.TryParse(
        Console.ReadLine(),
        NumberStyles.Integer,
        CultureInfo.InvariantCulture,
        out var localPort) ||
    localPort is < 1 or > 65535)
{
    throw new ArgumentException("Invalid local port.");
}

// ============================================================
// ADVERTISED ADDRESS
// ============================================================

Console.WriteLine();
Console.WriteLine("ADVERTISED ADDRESS");
Console.WriteLine("----------------------------------------");
Console.WriteLine("127.0.0.1       - another node on this computer");
Console.WriteLine("192.168.x.x     - another computer in your LAN");
Console.WriteLine("Public IP/DNS   - nodes connecting over the Internet");
Console.WriteLine();

Console.Write(
    "Advertised IP/hostname (empty = auto-detect LAN IPv4): "
);

var advertisedHostInput = Console.ReadLine()?.Trim() ?? "";

var advertisedHost = string.IsNullOrWhiteSpace(advertisedHostInput)
    ? DetectAdvertisedHost()
    : advertisedHostInput;

if (!IsValidHost(advertisedHost))
{
    throw new ArgumentException(
        "Invalid advertised IP address or hostname."
    );
}

Console.WriteLine(
    $"[P2P] This node will advertise: {advertisedHost}:{localPort}"
);

var storage = new NodeStorage(localPort);

// ============================================================
// RESTORE BLOCKCHAIN AND WALLETS
// ============================================================

BlockChain blockChain;
WalletManager walletManager;

NodeState? restoredState = null;

if (storage.TryLoad(out var savedState, out var loadError) &&
    savedState is not null)
{
    Console.WriteLine("[LOAD] Existing node state found.");

    var candidateChain = new BlockChain(
        initialDifficulty,
        miningWorkers
    );

    var candidateWallets = new WalletManager();

    var chainValid = candidateChain.TryRestoreChain(
        savedState.Chain,
        savedState.Difficulty,
        out var chainError
    );

    string walletError = string.Empty;

    var walletsValid = chainValid &&
        candidateWallets.TryRestore(
            savedState.Wallets,
            savedState.ActiveWalletAddress,
            out walletError
        );

    if (chainValid && walletsValid)
    {
        blockChain = candidateChain;
        walletManager = candidateWallets;
        restoredState = savedState;

        Console.WriteLine("[OK] Blockchain restored.");
        Console.WriteLine("[OK] Wallets restored.");
        Console.WriteLine($"Blocks: {blockChain.Chain.Count}");
        Console.WriteLine($"Wallets: {walletManager.Count}");
    }
    else
    {
        candidateWallets.Dispose();

        blockChain = new BlockChain(
            initialDifficulty,
            miningWorkers
        );

        walletManager = new WalletManager();

        Console.WriteLine("[WARNING] Saved state rejected.");
        Console.WriteLine($"Blockchain: {chainError}");

        if (chainValid)
            Console.WriteLine($"Wallets: {walletError}");
    }
}
else
{
    blockChain = new BlockChain(
        initialDifficulty,
        miningWorkers
    );

    walletManager = new WalletManager();

    if (!string.IsNullOrWhiteSpace(loadError))
        Console.WriteLine($"[WARNING] {loadError}");

    Console.WriteLine("[INFO] Creating a new node.");
}

// Create initial wallets only if there are no restored wallets.

if (walletManager.Count == 0)
{
    walletManager.CreateWallet("Alice");
    walletManager.CreateWallet("Bob");
    walletManager.CreateWallet("Charlie");
    walletManager.CreateWallet("Miner");

    Console.WriteLine("[OK] Initial wallets created.");
}

using var walletManagerLifetime = walletManager;

// ============================================================
// MEMPOOL RESTORE
// ============================================================

var transactionPool = new TransactionPool();

if (restoredState is not null)
{
    var confirmedIds = blockChain.Chain
        .SelectMany(block => block.Transactions)
        .Select(transaction => transaction.Id);

    var rejected = transactionPool.Restore(
        restoredState.Mempool,
        blockChain.GetBalances(),
        confirmedIds
    );

    Console.WriteLine(
        $"[LOAD] Mempool transactions: {transactionPool.Transactions.Count}"
    );

    Console.WriteLine(
        $"[LOAD] Rejected transactions: {rejected.Count}"
    );
}

// ============================================================
// SERVICES
// ============================================================

var stateLock = new object();

var merkleService = new MerkleService();

using var p2pService = new P2PService(
    blockChain,
    localPort,
    transactionPool,
    advertisedHost
);

// Restore known peers.

if (restoredState is not null)
{
    foreach (var peer in restoredState.Peers)
    {
        if (peer is null)
            continue;

        TryAddPeer(peer.Ip, peer.Port, false);
    }
}

// ============================================================
// BOOTSTRAP NODE
// ============================================================

Console.WriteLine();
Console.WriteLine("BOOTSTRAP NODE");

Console.Write(
    "Bootstrap node IP/hostname (empty to skip): "
);

var bootstrapHost = Console.ReadLine()?.Trim() ?? "";

if (!string.IsNullOrWhiteSpace(bootstrapHost))
{
    Console.Write("Bootstrap node port: ");

    if (int.TryParse(
            Console.ReadLine(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var bootstrapPort))
    {
        TryAddPeer(
            bootstrapHost,
            bootstrapPort
        );
    }
    else
    {
        Console.WriteLine("[WARNING] Invalid bootstrap port.");
    }
}

p2pService.StateChanged += HandleP2PStateChanged;

// ============================================================
// START P2P LISTENER AND DISCOVERY
// ============================================================

bool p2pStarted = false;

try
{
    p2pService.StartListening();

    p2pStarted = true;

    Console.WriteLine("[P2P] Node is listening.");

    await p2pService.BootstrapAsync();
}
catch (Exception exception)
{
    Console.WriteLine(
        $"[WARNING] P2P initialization failed: {exception.Message}"
    );
}

// ============================================================
// SAVE INITIAL STATE
// ============================================================

SaveNodeState();

// ============================================================
// MAIN MENU
// ============================================================

var exitRequested = false;

while (!exitRequested)
{
    if (!Console.IsOutputRedirected)
        Console.Clear();

    Console.WriteLine("========================================");
    Console.WriteLine("           BLOCKCHAIN MENU");
    Console.WriteLine("========================================");

    Console.WriteLine($"Node port: {localPort}");
    Console.WriteLine($"Advertised address: {advertisedHost}");
    Console.WriteLine($"Blocks: {blockChain.Chain.Count}");
    Console.WriteLine($"Difficulty: {blockChain.Difficulty}");
    Console.WriteLine($"Wallets: {walletManager.Count}");

    Console.WriteLine(
        $"Active wallet: {walletManager.ActiveWallet?.Name ?? "None"}"
    );

    Console.WriteLine(
        $"Mempool: {transactionPool.Transactions.Count}"
    );

    Console.WriteLine(
        $"Known peers: {p2pService.GetPeerSnapshot().Count}"
    );

    Console.WriteLine("----------------------------------------");
    Console.WriteLine("1.  Mine and broadcast a block");
    Console.WriteLine("2.  Add transaction");
    Console.WriteLine("3.  Display blockchain");
    Console.WriteLine("4.  Display transactions");
    Console.WriteLine("5.  Validate blockchain");
    Console.WriteLine("6.  Increase mining difficulty");
    Console.WriteLine("7.  Display wallet balances");
    Console.WriteLine("8.  Exit");
    Console.WriteLine("9.  Economy Audit");
    Console.WriteLine("10. Check Peers");
    Console.WriteLine("11. Display wallets");
    Console.WriteLine("12. Create wallet");
    Console.WriteLine("13. Select active wallet");
    Console.WriteLine("14. Transaction Explorer / Merkle Proof");
    Console.WriteLine("15. Add peer");
    Console.WriteLine("----------------------------------------");

    Console.Write("Choice: ");

    var choice = Console.ReadLine()?.Trim();

    Console.WriteLine();

    switch (choice)
    {
        // ====================================================
        // 1. MINE BLOCK
        // ====================================================

        case "1":
        {
            Block? minedBlock = null;

            lock (stateLock)
            {
                var miner = walletManager.ActiveWallet;

                if (miner is null)
                {
                    Console.WriteLine("No active wallet.");
                    break;
                }

                var transactions = transactionPool.Take(
                    maximumTransactionsPerBlock
                );

                try
                {
                    lock (blockChain.Chain)
                    {
                        minedBlock = blockChain.MineBlock(
                            transactions,
                            miner.Address
                        );
                    }

                    Console.WriteLine(
                        $"Block {minedBlock.Index} successfully mined."
                    );

                    Console.WriteLine(
                        $"Transactions: {minedBlock.Transactions.Count}"
                    );

                    Console.WriteLine($"Miner: {miner.Name}");

                    Console.WriteLine(
                        $"Reward: {minedBlock.CoinbaseTransaction?.Amount:F2}"
                    );

                    Console.WriteLine($"Nonce: {minedBlock.Nonce}");
                    Console.WriteLine($"Hash: {minedBlock.Hash}");

                    Console.WriteLine(
                        $"Mining duration: {minedBlock.MiningDuration.TotalSeconds:F4}s"
                    );

                    RevalidateMempool();
                }
                catch (Exception exception)
                {
                    Console.WriteLine(
                        $"Mining failed: {exception.Message}"
                    );

                    foreach (var transaction in transactions)
                    {
                        transactionPool.TryAdd(
                            transaction,
                            blockChain.GetBalances(),
                            out _
                        );
                    }
                }
            }

            if (minedBlock is not null)
            {
                try
                {
                    if (p2pStarted)
                    {
                        await p2pService.BroadcastBlockAsync(
                            minedBlock
                        );

                        Console.WriteLine(
                            "[P2P] Block broadcast completed."
                        );
                    }
                    else
                    {
                        Console.WriteLine(
                            "[P2P] Listener is unavailable. Block was not broadcast."
                        );
                    }
                }
                catch (Exception exception)
                {
                    Console.WriteLine(
                        $"[P2P] Broadcast failed: {exception.Message}"
                    );
                }
            }

            break;
        }

        // ====================================================
        // 2. ADD TRANSACTION
        // ====================================================

        case "2":
        {
            var sender = walletManager.ActiveWallet;

            if (sender is null)
            {
                Console.WriteLine("No active wallet.");
                break;
            }

            Console.WriteLine($"Active sender: {sender.Name}");
            Console.WriteLine($"Address: {sender.Address}");

            Console.Write("Recipient address: ");

            var recipientAddress =
                Console.ReadLine()?.Trim() ?? "";

            if (!IsValidAddress(recipientAddress))
            {
                Console.WriteLine("Invalid recipient address.");
                break;
            }

            Console.Write("Amount: ");

            if (!decimal.TryParse(
                    Console.ReadLine(),
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var amount) ||
                amount <= 0)
            {
                Console.WriteLine("Enter a positive amount.");
                break;
            }

            Console.Write("Fee (default 0.1): ");

            var feeInput = Console.ReadLine();

            decimal fee;

            if (string.IsNullOrWhiteSpace(feeInput))
            {
                fee = 0.1m;
            }
            else if (!decimal.TryParse(
                         feeInput,
                         NumberStyles.Number,
                         CultureInfo.InvariantCulture,
                         out fee) ||
                     fee < 0)
            {
                Console.WriteLine("Invalid fee.");
                break;
            }

            try
            {
                var transaction = sender.CreateTransaction(
                    recipientAddress,
                    amount,
                    fee
                );

                bool accepted;
                decimal availableBalance;

                lock (stateLock)
                {
                    accepted = transactionPool.TryAdd(
                        transaction,
                        blockChain.GetBalances(),
                        out availableBalance
                    );
                }

                if (accepted)
                {
                    Console.WriteLine("[OK] Transaction signed.");
                    Console.WriteLine("[OK] Transaction added to Mempool.");

                    Console.WriteLine(
                        $"Transaction ID: {transaction.Id}"
                    );

                    if (p2pStarted)
                    {
                        await p2pService.BroadcastTransactionAsync(
                            transaction
                        );

                        Console.WriteLine(
                            "[P2P] Transaction broadcast completed."
                        );
                    }
                    else
                    {
                        Console.WriteLine(
                            "[P2P] Listener is unavailable. Transaction remains local."
                        );
                    }
                }
                else
                {
                    Console.WriteLine(
                        $"Transaction rejected. Available: {availableBalance:F2}"
                    );
                }
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    $"Transaction error: {exception.Message}"
                );
            }

            break;
        }

        // ====================================================
        // 3. DISPLAY BLOCKCHAIN
        // ====================================================

        case "3":
        {
            lock (stateLock)
            {
                var displayService = new DisplayService();

                displayService.DisplayChain(blockChain);
            }

            break;
        }

        // ====================================================
        // 4. DISPLAY TRANSACTIONS
        // ====================================================

        case "4":
        {
            lock (stateLock)
            {
                Console.WriteLine("CONFIRMED TRANSACTIONS");
                Console.WriteLine("----------------------------------------");

                foreach (var block in blockChain.Chain)
                {
                    foreach (var transaction in block.Transactions)
                    {
                        Console.WriteLine(
                            $"Block {block.Index}: " +
                            $"{transaction.Id} " +
                            $"{transaction.From} -> {transaction.To}, " +
                            $"{transaction.Amount:F2}, Fee: {transaction.Fee:F2}"
                        );
                    }
                }

                Console.WriteLine();
                Console.WriteLine("MEMPOOL");
                Console.WriteLine("----------------------------------------");

                if (transactionPool.Transactions.Count == 0)
                    Console.WriteLine("Mempool is empty.");

                foreach (var transaction in transactionPool.Transactions)
                {
                    Console.WriteLine(
                        $"{transaction.Id}: " +
                        $"{transaction.From} -> {transaction.To}, " +
                        $"{transaction.Amount:F2}, Fee: {transaction.Fee:F2}"
                    );
                }
            }

            break;
        }

        // ====================================================
        // 5. VALIDATE BLOCKCHAIN
        // ====================================================

        case "5":
        {
            lock (stateLock)
            {
                lock (blockChain.Chain)
                {
                    Console.WriteLine(
                        blockChain.IsChainValid()
                            ? "[OK] Blockchain is valid."
                            : "[ERROR] Blockchain is NOT valid."
                    );
                }
            }

            break;
        }

        // ====================================================
        // 6. INCREASE DIFFICULTY
        // ====================================================

        case "6":
        {
            try
            {
                lock (stateLock)
                {
                    blockChain.IncreaseDifficulty();

                    Console.WriteLine(
                        $"Difficulty increased to {blockChain.Difficulty}."
                    );
                }
            }
            catch (Exception exception)
            {
                Console.WriteLine(exception.Message);
            }

            break;
        }

        // ====================================================
        // 7. DISPLAY WALLET BALANCES
        // ====================================================

        case "7":
        {
            lock (stateLock)
            {
                var balances = blockChain.GetBalances();

                Console.WriteLine("WALLET BALANCES");
                Console.WriteLine("========================================");

                foreach (var wallet in walletManager.Wallets)
                {
                    balances.TryGetValue(
                        wallet.Address,
                        out var confirmed
                    );

                    decimal reserved = 0;
                    decimal pendingIncoming = 0;

                    foreach (var transaction in transactionPool.Transactions)
                    {
                        if (string.Equals(
                                transaction.From,
                                wallet.Address,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            reserved += transaction.Amount + transaction.Fee;
                        }

                        if (string.Equals(
                                transaction.To,
                                wallet.Address,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            pendingIncoming += transaction.Amount;
                        }
                    }

                    var available = confirmed + pendingIncoming - reserved;

                    var active = walletManager.ActiveWallet == wallet
                        ? " [ACTIVE]"
                        : "";

                    Console.WriteLine();
                    Console.WriteLine($"{wallet.Name}{active}");
                    Console.WriteLine($"Address: {wallet.Address}");
                    Console.WriteLine($"Confirmed: {confirmed:F2}");
                    Console.WriteLine($"Reserved: {reserved:F2}");
                    Console.WriteLine($"Pending incoming: {pendingIncoming:F2}");
                    Console.WriteLine($"Available: {available:F2}");
                }
            }

            break;
        }

        // ====================================================
        // 8. EXIT
        // ====================================================

        case "8":
        {
            exitRequested = true;
            break;
        }

        // ====================================================
        // 9. ECONOMY AUDIT
        // ====================================================

        case "9":
        {
            lock (stateLock)
            {
                var audit = blockChain.GetEconomyAudit(
                    walletManager.Wallets.Select(wallet => wallet.Address)
                );

                var walletNamesByAddress = walletManager.Wallets
                    .ToDictionary(
                        wallet => wallet.Address,
                        wallet => wallet.Name,
                        StringComparer.OrdinalIgnoreCase
                    );

                Console.WriteLine("============================================================");
                Console.WriteLine("                    ECONOMY AUDIT");
                Console.WriteLine("============================================================");

                Console.WriteLine("Current wallet balances:");

                foreach (var (address, balance) in audit.WalletBalances
                             .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var name = walletNamesByAddress.TryGetValue(
                        address,
                        out var walletName)
                        ? walletName
                        : "Unknown wallet";

                    Console.WriteLine(
                        $"  {name,-15} ({address}): {balance,10:F2} coins"
                    );
                }

                Console.WriteLine("------------------------------------------------------------");

                Console.WriteLine(
                    $"Total wallet balances:          {audit.TotalWalletBalances,10:F2}"
                );

                Console.WriteLine(
                    $"Total fees paid:                 {audit.TotalFeesPaid,10:F2}"
                );

                Console.WriteLine(
                    $"Coins created by mining:        {audit.TotalCoinsCreatedByMining,10:F2}"
                );

                Console.WriteLine("Transactions recorded in blockchain:");

                var recordedTransactions = blockChain.Chain
                    .SelectMany(block => block.Transactions)
                    .ToList();

                if (recordedTransactions.Count == 0)
                    Console.WriteLine("  No transactions yet.");

                foreach (var transaction in recordedTransactions)
                {
                    var fromName = walletManager.Wallets
                        .FirstOrDefault(wallet =>
                            wallet.Address == transaction.From)?.Name
                        ?? transaction.From;

                    var toName = walletManager.Wallets
                        .FirstOrDefault(wallet =>
                            wallet.Address == transaction.To)?.Name
                        ?? transaction.To;

                    Console.WriteLine(
                        $"  {fromName} -> {toName}: " +
                        $"{transaction.Amount:F2}; " +
                        $"Fee: {transaction.Fee:F2}; " +
                        $"ID: {transaction.Id}"
                    );
                }

                Console.WriteLine("------------------------------------------------------------");

                Console.WriteLine(
                    audit.IsBalanced
                        ? "[OK] Blockchain economy is balanced."
                        : "[WARNING] Blockchain economy is NOT balanced."
                );

                Console.WriteLine("============================================================");
            }

            break;
        }

        // ====================================================
        // 10. CHECK PEERS
        // ====================================================

        case "10":
        {
            if (p2pStarted)
                await p2pService.CheckPeersAsync();
            else
                Console.WriteLine("[P2P] Listener is not running.");

            break;
        }

        // ====================================================
        // 11. DISPLAY WALLETS
        // ====================================================

        case "11":
        {
            lock (stateLock)
            {
                Console.WriteLine("WALLETS");
                Console.WriteLine("========================================");

                foreach (var wallet in walletManager.Wallets)
                {
                    var isActive = walletManager.ActiveWallet == wallet;

                    Console.WriteLine();
                    Console.WriteLine(
                        $"{wallet.Name}{(isActive ? " [ACTIVE]" : "")}"
                    );

                    Console.WriteLine($"Address: {wallet.Address}");
                }

                Console.WriteLine();
                Console.WriteLine($"Total wallets: {walletManager.Count}");
            }

            break;
        }

        // ====================================================
        // 12. CREATE WALLET
        // ====================================================

        case "12":
        {
            Console.Write("New wallet name: ");

            var name = Console.ReadLine()?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(name))
            {
                Console.WriteLine("Wallet name cannot be empty.");
                break;
            }

            try
            {
                Wallet wallet;

                lock (stateLock)
                {
                    wallet = walletManager.CreateWallet(name);
                }

                Console.WriteLine("[OK] Wallet created.");
                Console.WriteLine($"Name: {wallet.Name}");
                Console.WriteLine($"Address: {wallet.Address}");
            }
            catch (Exception exception)
            {
                Console.WriteLine(exception.Message);
            }

            break;
        }

        // ====================================================
        // 13. SELECT ACTIVE WALLET
        // ====================================================

        case "13":
        {
            lock (stateLock)
            {
                Console.WriteLine("Available wallets:");

                foreach (var wallet in walletManager.Wallets)
                {
                    Console.WriteLine(
                        $"{wallet.Name} — {wallet.Address}"
                    );
                }
            }

            Console.Write("Enter wallet name or address: ");

            var walletIdentifier = Console.ReadLine()?.Trim() ?? "";

            lock (stateLock)
            {
                if (walletManager.TrySetActiveWallet(walletIdentifier))
                {
                    Console.WriteLine(
                        $"Active wallet: {walletManager.ActiveWallet?.Name}"
                    );
                }
                else
                {
                    Console.WriteLine("Wallet not found.");
                }
            }

            break;
        }

        // ====================================================
        // 14. TRANSACTION EXPLORER / MERKLE PROOF
        // ====================================================

        case "14":
        {
            Console.Write("Enter transaction ID: ");

            var transactionId = Console.ReadLine()?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(transactionId))
            {
                Console.WriteLine("Transaction ID is required.");
                break;
            }

            Transaction? localTransaction = null;
            Block? containingBlock = null;

            // ------------------------------------------------
            // SEARCH LOCAL BLOCKCHAIN AND MEMPOOL
            // ------------------------------------------------

            lock (stateLock)
            {
                lock (blockChain.Chain)
                {
                    foreach (var block in blockChain.Chain)
                    {
                        localTransaction = block.Transactions
                            .FirstOrDefault(transaction =>
                                string.Equals(
                                    transaction.Id,
                                    transactionId,
                                    StringComparison.Ordinal));

                        if (localTransaction is not null)
                        {
                            containingBlock = block;
                            break;
                        }
                    }
                }

                if (localTransaction is not null &&
                    containingBlock is not null)
                {
                    var confirmations =
                        blockChain.Chain.Count - containingBlock.Index;

                    Console.WriteLine("----------------------------------------");
                    Console.WriteLine("LOCAL TRANSACTION FOUND");
                    Console.WriteLine("----------------------------------------");

                    Console.WriteLine($"ID: {localTransaction.Id}");
                    Console.WriteLine($"From: {localTransaction.From}");
                    Console.WriteLine($"To: {localTransaction.To}");
                    Console.WriteLine($"Amount: {localTransaction.Amount:F2}");
                    Console.WriteLine($"Fee: {localTransaction.Fee:F2}");
                    Console.WriteLine($"Timestamp: {localTransaction.TimeStamp:O}");

                    Console.WriteLine("Status: CONFIRMED");
                    Console.WriteLine($"Block: {containingBlock.Index}");
                    Console.WriteLine($"Confirmations: {confirmations}");

                    Console.WriteLine(
                        $"Block Hash: {containingBlock.Hash}"
                    );

                    Console.WriteLine(
                        $"Merkle Root: {containingBlock.MerkleRoot}"
                    );

                    // ----------------------------------------
                    // LOCAL MERKLE PROOF
                    // ----------------------------------------

                    Console.WriteLine();
                    Console.WriteLine("LOCAL MERKLE PROOF");
                    Console.WriteLine("----------------------------------------");

                    var localProof = blockChain.GetTransactionProof(
                        localTransaction.Id
                    );

                    if (localProof is null)
                    {
                        Console.WriteLine("Merkle proof unavailable.");
                    }
                    else
                    {
                        for (int i = 0; i < localProof.Count; i++)
                        {
                            var step = localProof[i];

                            Console.WriteLine($"Step {i + 1}");
                            Console.WriteLine($"Sibling hash: {step.SiblingHash}");

                            Console.WriteLine(
                                $"Sibling is left: {step.SiblingIsLeft}"
                            );
                        }

                        bool localProofValid = merkleService.VerifyProof(
                            localTransaction,
                            localProof,
                            containingBlock.MerkleRoot
                        );

                        Console.WriteLine();

                        Console.WriteLine(
                            localProofValid
                                ? "[OK] Local Merkle Proof is valid."
                                : "[ERROR] Local Merkle Proof is invalid."
                        );
                    }
                }
                else
                {
                    // Search local Mempool.

                    localTransaction = transactionPool.Transactions
                        .FirstOrDefault(transaction =>
                            string.Equals(
                                transaction.Id,
                                transactionId,
                                StringComparison.Ordinal));

                    if (localTransaction is not null)
                    {
                        Console.WriteLine("----------------------------------------");
                        Console.WriteLine("TRANSACTION FOUND IN LOCAL MEMPOOL");
                        Console.WriteLine("----------------------------------------");

                        Console.WriteLine($"ID: {localTransaction.Id}");
                        Console.WriteLine($"From: {localTransaction.From}");
                        Console.WriteLine($"To: {localTransaction.To}");
                        Console.WriteLine($"Amount: {localTransaction.Amount:F2}");
                        Console.WriteLine($"Fee: {localTransaction.Fee:F2}");
                        Console.WriteLine($"Timestamp: {localTransaction.TimeStamp:O}");

                        Console.WriteLine("Status: PENDING");
                        Console.WriteLine("Block: Not assigned yet.");
                        Console.WriteLine("Confirmations: 0");
                        Console.WriteLine("Merkle Proof: Not available.");
                    }
                    else
                    {
                        Console.WriteLine(
                            "[INFO] Transaction not found locally."
                        );
                    }
                }
            }

            // ------------------------------------------------
            // REMOTE MERKLE PROOF REQUEST
            // ------------------------------------------------

            Console.WriteLine();

            Console.Write(
                "Request transaction from other nodes? (y/N): "
            );

            var remoteChoice = Console.ReadLine()?.Trim();

            if (!string.Equals(
                    remoteChoice,
                    "y",
                    StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!p2pStarted)
            {
                Console.WriteLine(
                    "[P2P] Network listener is not running."
                );

                break;
            }

            Console.WriteLine();
            Console.WriteLine(
                "[P2P] Requesting Merkle Proof from known peers..."
            );

            var remoteResult =
                await p2pService.RequestMerkleProofFromPeersAsync(
                    transactionId
                );

            if (remoteResult is null)
            {
                Console.WriteLine(
                    "[P2P] No peer returned a Merkle Proof response."
                );

                break;
            }

            var remotePeer = remoteResult.Peer;
            var remoteResponse = remoteResult.Response;

            Console.WriteLine();
            Console.WriteLine("========================================");
            Console.WriteLine("         REMOTE EXPLORER RESULT");
            Console.WriteLine("========================================");

            Console.WriteLine(
                $"Source peer: {remotePeer.Ip}:{remotePeer.Port}"
            );

            Console.WriteLine(
                $"Status: {remoteResponse.Status}"
            );

            // ------------------------------------------------
            // REMOTE PENDING TRANSACTION
            // ------------------------------------------------

            if (remoteResponse.Status.Equals(
                    "PENDING",
                    StringComparison.OrdinalIgnoreCase))
            {
                var pending = remoteResponse.Transaction;

                if (pending is not null)
                {
                    Console.WriteLine($"ID: {pending.Id}");
                    Console.WriteLine($"From: {pending.From}");
                    Console.WriteLine($"To: {pending.To}");
                    Console.WriteLine($"Amount: {pending.Amount:F2}");
                    Console.WriteLine($"Fee: {pending.Fee:F2}");
                    Console.WriteLine($"Timestamp: {pending.TimeStamp:O}");
                }

                Console.WriteLine();
                Console.WriteLine(
                    "[INFO] Transaction is in the remote Mempool."
                );

                Console.WriteLine(
                    "[INFO] Merkle Proof does not exist until the transaction is included in a block."
                );

                break;
            }

            // ------------------------------------------------
            // REMOTE TRANSACTION NOT FOUND
            // ------------------------------------------------

            if (remoteResponse.Status.Equals(
                    "NOT_FOUND",
                    StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(
                    "[INFO] Transaction was not found on the responding peer."
                );

                break;
            }

            if (remoteResponse.Status.Equals(
                    "INVALID_CHAIN",
                    StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(
                    "[ERROR] Remote peer has an invalid blockchain."
                );

                break;
            }

            // ------------------------------------------------
            // REMOTE CONFIRMED TRANSACTION
            // ------------------------------------------------

            if (!remoteResponse.Status.Equals(
                    "CONFIRMED",
                    StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(
                    "[ERROR] Unknown response status."
                );

                break;
            }

            var remoteTransaction = remoteResponse.Transaction;

            if (remoteTransaction is null)
            {
                Console.WriteLine(
                    "[ERROR] Remote response does not contain a transaction."
                );

                break;
            }

            Console.WriteLine();
            Console.WriteLine("REMOTE TRANSACTION");
            Console.WriteLine("----------------------------------------");

            Console.WriteLine($"ID: {remoteTransaction.Id}");
            Console.WriteLine($"From: {remoteTransaction.From}");
            Console.WriteLine($"To: {remoteTransaction.To}");
            Console.WriteLine($"Amount: {remoteTransaction.Amount:F2}");
            Console.WriteLine($"Fee: {remoteTransaction.Fee:F2}");
            Console.WriteLine($"Timestamp: {remoteTransaction.TimeStamp:O}");

            Console.WriteLine(
                $"Block index: {remoteResponse.BlockIndex}"
            );

            Console.WriteLine(
                $"Block hash: {remoteResponse.BlockHash}"
            );

            Console.WriteLine(
                $"Remote Merkle Root: {remoteResponse.MerkleRoot}"
            );

            Console.WriteLine(
                $"Remote confirmations: {remoteResponse.Confirmations}"
            );

            // ------------------------------------------------
            // DISPLAY REMOTE PROOF
            // ------------------------------------------------

            Console.WriteLine();
            Console.WriteLine("REMOTE MERKLE PROOF");
            Console.WriteLine("----------------------------------------");

            var remoteProof = remoteResponse.Proof;

            if (remoteProof is null || remoteProof.Count == 0)
            {
                Console.WriteLine(
                    "Proof contains no sibling hashes."
                );
            }
            else
            {
                for (int i = 0; i < remoteProof.Count; i++)
                {
                    var step = remoteProof[i];

                    Console.WriteLine($"Step {i + 1}");
                    Console.WriteLine($"Sibling hash: {step.SiblingHash}");

                    Console.WriteLine(
                        $"Sibling is left: {step.SiblingIsLeft}"
                    );
                }
            }

            // ------------------------------------------------
            // INDEPENDENT LOCAL VERIFICATION
            // ------------------------------------------------

            Console.WriteLine();
            Console.WriteLine("INDEPENDENT LOCAL VERIFICATION");
            Console.WriteLine("----------------------------------------");

            bool verified = false;
            string verificationReason = string.Empty;
            int localConfirmations = 0;

            lock (stateLock)
            {
                lock (blockChain.Chain)
                {
                    // The proof must be checked against a valid local chain.

                    if (!blockChain.IsChainValid())
                    {
                        verificationReason =
                            "Local blockchain is invalid.";
                    }
                    else if (!string.Equals(
                                 remoteTransaction.Id,
                                 transactionId,
                                 StringComparison.Ordinal))
                    {
                        verificationReason =
                            "Returned transaction ID does not match the requested ID.";
                    }
                    else if (remoteTransaction.IsCoinbase ||
                             !remoteTransaction.HasValidSignature())
                    {
                        verificationReason =
                            "Returned transaction has an invalid signature or is a coinbase transaction.";
                    }
                    else if (remoteResponse.BlockIndex is not int blockIndex ||
                             blockIndex < 0 ||
                             blockIndex >= blockChain.Chain.Count)
                    {
                        verificationReason =
                            "Corresponding block is missing from the local blockchain.";
                    }
                    else
                    {
                        var localBlock = blockChain.Chain[blockIndex];

                        localConfirmations =
                            blockChain.Chain.Count - localBlock.Index;

                        // Verify the block hash.

                        if (!string.Equals(
                                localBlock.Hash,
                                remoteResponse.BlockHash,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            verificationReason =
                                "The remote block is different from the local block.";
                        }
                        // Verify that the remote Merkle Root
                        // is exactly the one stored in the local block.

                        else if (!string.Equals(
                                     localBlock.MerkleRoot,
                                     remoteResponse.MerkleRoot,
                                     StringComparison.OrdinalIgnoreCase))
                        {
                            verificationReason =
                                "Remote Merkle Root does not match the local block.";
                        }
                        else
                        {
                            // The transaction and proof are checked using
                            // the locally stored Merkle Root.
                            //
                            // No transaction list is received from the peer.

                            verified = merkleService.VerifyProof(
                                remoteTransaction,
                                remoteProof ?? new List<MerkleProofStep>(),
                                localBlock.MerkleRoot
                            );

                            if (!verified)
                            {
                                verificationReason =
                                    "Merkle Proof verification failed.";
                            }
                        }
                    }
                }
            }

            Console.WriteLine();

            if (verified)
            {
                Console.WriteLine(
                    "[OK] REMOTE MERKLE PROOF IS VALID."
                );

                Console.WriteLine(
                    "[OK] Transaction belongs to the local block."
                );

                Console.WriteLine(
                    $"Local confirmations: {localConfirmations}"
                );
            }
            else
            {
                Console.WriteLine(
                    "[UNVERIFIED] Merkle Proof was NOT confirmed locally."
                );

                Console.WriteLine(
                    $"Reason: {verificationReason}"
                );

                if (verificationReason.Contains(
                        "missing",
                        StringComparison.OrdinalIgnoreCase) ||
                    verificationReason.Contains(
                        "different from the local block",
                        StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(
                        "[INFO] Synchronize the blockchain using option 10 and try again."
                    );
                }
            }

            Console.WriteLine("========================================");

            break;
        }

        // ====================================================
        // 15. ADD PEER
        // ====================================================

        case "15":
        {
            Console.Write("Peer IP/hostname: ");

            var peerHost = Console.ReadLine()?.Trim() ?? "";

            Console.Write("Peer port: ");

            if (!int.TryParse(
                    Console.ReadLine(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var peerPort))
            {
                Console.WriteLine("Invalid port.");
                break;
            }

            TryAddPeer(
                peerHost,
                peerPort
            );

            break;
        }

        default:
        {
            Console.WriteLine("Unknown option. Select 1-15.");
            break;
        }
    }

    SaveNodeState();

    if (!exitRequested)
    {
        Console.WriteLine();
        Console.WriteLine("Press Enter to continue...");
        Console.ReadLine();
    }
}

// ============================================================
// FINAL SAVE
// ============================================================

SaveNodeState();

Console.WriteLine();
Console.WriteLine("Node stopped.");
Console.WriteLine("State successfully saved.");

// ============================================================
// LOCAL FUNCTIONS
// ============================================================

void SaveNodeState()
{
    try
    {
        lock (stateLock)
        {
            lock (blockChain.Chain)
            {
                if (!blockChain.IsChainValid())
                {
                    Console.WriteLine(
                        "[SAVE ERROR] Blockchain is invalid. State was not saved."
                    );

                    return;
                }

                var state = new NodeState
                {
                    Version = 1,

                    Difficulty = blockChain.Difficulty,

                    Chain = blockChain.Chain.ToList(),

                    Mempool = transactionPool.Transactions.ToList(),

                    Wallets = walletManager.Export(),

                    ActiveWalletAddress =
                        walletManager.ActiveWallet?.Address,

                    Peers = p2pService.GetPeerSnapshot().ToList()
                };

                storage.Save(state);
            }
        }

        Console.WriteLine("[SAVE] Node state saved.");
    }
    catch (Exception exception)
    {
        Console.WriteLine(
            $"[SAVE ERROR] {exception.Message}"
        );
    }
}

void HandleP2PStateChanged()
{
    lock (stateLock)
    {
        RevalidateMempool();
        SaveNodeState();
    }
}

void RevalidateMempool()
{
    lock (blockChain.Chain)
    {
        var confirmedIds = blockChain.Chain
            .SelectMany(block => block.Transactions)
            .Select(transaction => transaction.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rejected = transactionPool.Revalidate(
            blockChain.GetBalances(),
            confirmedIds
        );

        if (rejected.Count > 0)
        {
            Console.WriteLine(
                $"[MEMPOOL] Removed {rejected.Count} invalid or confirmed transactions."
            );
        }
    }
}

bool TryAddPeer(
    string host,
    int port,
    bool showMessage = true)
{
    if (!IsValidHost(host))
    {
        if (showMessage)
            Console.WriteLine("Invalid IP address or hostname.");

        return false;
    }

    if (port is < 1 or > 65535)
    {
        if (showMessage)
            Console.WriteLine("Invalid peer port.");

        return false;
    }

    if (!p2pService.TryAddPeer(host, port))
    {
        if (showMessage)
        {
            Console.WriteLine(
                "Peer was not added. It may be a duplicate, this node itself, or the peer limit may have been reached."
            );
        }

        return false;
    }

    if (showMessage)
    {
        Console.WriteLine(
            $"[P2P] Added peer {host}:{port}"
        );
    }

    return true;
}

bool IsValidAddress(string address)
{
    return address.Length == 16 &&
           address.All(Uri.IsHexDigit);
}

bool IsValidHost(string host)
{
    if (string.IsNullOrWhiteSpace(host))
        return false;

    host = host.Trim();

    if (host.Length > 253 || host.Any(char.IsWhiteSpace))
        return false;

    if (IPAddress.TryParse(host, out var address))
    {
        return !address.Equals(IPAddress.Any) &&
               !address.Equals(IPAddress.IPv6Any);
    }

    return Uri.CheckHostName(host) == UriHostNameType.Dns;
}

string DetectAdvertisedHost()
{
    try
    {
        var addresses = Dns.GetHostAddresses(
            Dns.GetHostName()
        );

        var ipv4 = addresses.FirstOrDefault(address =>
            address.AddressFamily ==
                System.Net.Sockets.AddressFamily.InterNetwork &&
            !IPAddress.IsLoopback(address));

        if (ipv4 is not null)
            return ipv4.ToString();
    }
    catch
    {
        // Fall back to loopback.
    }

    return IPAddress.Loopback.ToString();
}