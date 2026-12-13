using System.Globalization;
using BlockChainP33;

const int difficulty = 1;
const int maximumTransactionsPerBlock = 4;

using var alice = new Wallet("Alice");
using var bob = new Wallet("Bob");
using var charlie = new Wallet("Charlie");
using var miner = new Wallet("Miner");

var wallets = new Dictionary<string, Wallet>(StringComparer.OrdinalIgnoreCase)
{
    [alice.Name] = alice,
    [bob.Name] = bob,
    [charlie.Name] = charlie,
    [miner.Name] = miner
};

var blockChain = new BlockChain(difficulty, miningWorkers: Math.Min(Environment.ProcessorCount, 4));
var transactionPool = new TransactionPool();
var displayService = new DisplayService();
Console.Write("Enter this node's port: ");
if (!int.TryParse(Console.ReadLine(), out var localPort)) throw new ArgumentException("Invalid local port.");
Console.Write("Enter peer node's port: ");
if (!int.TryParse(Console.ReadLine(), out var peerPort)) throw new ArgumentException("Invalid peer port.");
using var p2pService = new P2PService(blockChain, localPort);
p2pService.AddPeer("127.0.0.1", peerPort.ToString(CultureInfo.InvariantCulture));
p2pService.StartListening();

while (true)
{
    if (!Console.IsOutputRedirected)
        Console.Clear();
    Console.WriteLine("========================================");
    Console.WriteLine("BLOCKCHAIN MENU");
    Console.WriteLine("========================================");
    Console.WriteLine("1. Mine and broadcast a block");
    Console.WriteLine("2. Add transaction");
    Console.WriteLine("3. Display chain");
    Console.WriteLine("4. Display transactions");
    Console.WriteLine("5. Validate the chain");
    Console.WriteLine("6. Increase mining difficulty");
    Console.WriteLine("7. Display wallet balances");
    Console.WriteLine("8. Exit");
    Console.WriteLine("9. Economy Audit");
    Console.WriteLine("10. Check Peers");
    Console.Write("Choice: ");

    var choice = Console.ReadLine()?.Trim();
    if (choice == "8")
        break;

    Console.WriteLine();
    switch (choice)
    {
        case "1":
        {
            var transactions = transactionPool.Take(maximumTransactionsPerBlock);
            var block = blockChain.MineBlock(transactions, miner.Address);
            Console.WriteLine($"Mined block {block.Index}; transactions: {block.Transactions.Count}; nonce: {block.Nonce}; hash: {block.Hash}");
            Console.WriteLine($"Mining duration: {block.MiningDuration.TotalSeconds:F4} seconds");
            try
            {
                await p2pService.SendBroadcastAsync("block", block);
                Console.WriteLine($"Block broadcast to peer on port {peerPort}.");
            }
            catch (Exception exception) { Console.WriteLine($"Peer send failed: {exception.Message}"); }
            break;
        }
        case "2":
        {
            Console.WriteLine($"Wallets: {string.Join(", ", wallets.Keys)}");
            Console.Write("Sender: ");
            var senderName = Console.ReadLine()?.Trim() ?? string.Empty;
            Console.Write("Recipient: ");
            var recipientName = Console.ReadLine()?.Trim() ?? string.Empty;
            if (!wallets.TryGetValue(senderName, out var sender) || !wallets.TryGetValue(recipientName, out var recipient))
            {
                Console.WriteLine("Unknown wallet.");
                break;
            }

            Console.Write("Amount: ");
            if (!decimal.TryParse(Console.ReadLine(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            {
                Console.WriteLine("Enter a positive amount (for example 10.5).");
                break;
            }

            Console.Write("Fee (default 0.1): ");
            var feeInput = Console.ReadLine();
            var fee = string.IsNullOrWhiteSpace(feeInput)
                ? 0.1m
                : decimal.TryParse(feeInput, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedFee) ? parsedFee : -1m;
            if (fee < 0)
            {
                Console.WriteLine("Fee must be zero or greater.");
                break;
            }

            var transaction = sender.CreateTransaction(recipient.Address, amount, fee);
            if (transactionPool.TryAdd(transaction, blockChain.GetBalances(), out var availableBalance))
                Console.WriteLine($"Transaction {transaction.Id} signed by {sender.Name} and accepted into the mempool.");
            else if (!transaction.HasValidSignature())
                Console.WriteLine("Transaction rejected: invalid signature.");
            else
                Console.WriteLine($"Transaction rejected: insufficient balance. Available: {availableBalance:F2}.");
            break;
        }
        case "3":
            displayService.DisplayChain(blockChain);
            break;
        case "4":
            foreach (var block in blockChain.Chain)
                foreach (var transaction in block.Transactions)
                    Console.WriteLine($"Block {block.Index}: {transaction.Id} {transaction.From} -> {transaction.To}, {transaction.Amount:F2}, fee {transaction.Fee:F2}");
            break;
        case "5":
            Console.WriteLine(blockChain.IsChainValid() ? "Blockchain is valid." : "Blockchain is NOT valid.");
            break;
        case "6":
            try
            {
                blockChain.IncreaseDifficulty();
                Console.WriteLine($"Difficulty increased to {blockChain.Difficulty}.");
            }
            catch (Exception exception) { Console.WriteLine(exception.Message); }
            break;
        case "7":
        {
            var balances = blockChain.GetBalances();
            Console.WriteLine("Wallet balances:");
            foreach (var wallet in wallets.Values)
            {
                balances.TryGetValue(wallet.Address, out var balance);
                Console.WriteLine($"  {wallet.Name} ({wallet.Address}): {balance:F2}");
            }
            break;
        }
        case "9":
        {
            var audit = blockChain.GetEconomyAudit(wallets.Values.Select(wallet => wallet.Address));
            var walletNamesByAddress = wallets.Values.ToDictionary(wallet => wallet.Address, wallet => wallet.Name, StringComparer.OrdinalIgnoreCase);

            Console.WriteLine("============================================================");
            Console.WriteLine("                    ECONOMY AUDIT");
            Console.WriteLine("============================================================");
            Console.WriteLine("Current wallet balances:");
            foreach (var (address, balance) in audit.WalletBalances.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            {
                var name = walletNamesByAddress.TryGetValue(address, out var walletName) ? walletName : "Unknown wallet";
                Console.WriteLine($"  {name,-10} ({address}): {balance,10:F2} coins");
            }
            Console.WriteLine("------------------------------------------------------------");
            Console.WriteLine($"Total balances of all wallets:          {audit.TotalWalletBalances,10:F2} coins");
            Console.WriteLine($"Total fees paid:                        {audit.TotalFeesPaid,10:F2} coins");
            Console.WriteLine($"Coins created by mining (without fees): {audit.TotalCoinsCreatedByMining,10:F2} coins");
            Console.WriteLine("Transactions recorded in the chain:");
            var recordedTransactions = blockChain.Chain.SelectMany(block => block.Transactions).ToList();
            if (recordedTransactions.Count == 0)
                Console.WriteLine("  No transactions yet.");
            foreach (var transaction in recordedTransactions)
            {
                var fromName = wallets.Values.FirstOrDefault(wallet => wallet.Address == transaction.From)?.Name ?? transaction.From;
                var toName = wallets.Values.FirstOrDefault(wallet => wallet.Address == transaction.To)?.Name ?? transaction.To;
                Console.WriteLine($"  {fromName} -> {toName}: {transaction.Amount:F2} coins; fee {transaction.Fee:F2}; ID {transaction.Id}");
            }
            Console.WriteLine(audit.IsBalanced
                ? "[OK] Blockchain economy is balanced (balances == coins created by mining)."
                : "[WARNING] Blockchain economy is NOT balanced.");
            Console.WriteLine("============================================================");
            break;
        }
        case "10":
            await p2pService.CheckPeersAsync();
            break;
        default:
            Console.WriteLine("Unknown option. Select 1-10.");
            break;
    }

    Console.WriteLine("\nPress Enter to continue...");
    Console.ReadLine();
}
