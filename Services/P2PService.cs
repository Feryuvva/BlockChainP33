using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BlockChainP33;

// ============================================================
// NETWORK MERKLE PROOF RESPONSE
// ============================================================

public sealed class MerkleProofNetworkResponse
{
    public string Status { get; set; } = "NOT_FOUND";

    public Transaction? Transaction { get; set; }

    public int? BlockIndex { get; set; }

    public string? BlockHash { get; set; }

    public string? MerkleRoot { get; set; }

    public int? Confirmations { get; set; }

    public List<MerkleProofStep> Proof { get; set; } = new();

    public string? Message { get; set; }
}

public sealed record RemoteMerkleProofLookupResult(
    PeerNode Peer,
    MerkleProofNetworkResponse Response
);

// ============================================================
// P2P SERVICE
// ============================================================

public sealed class P2PService : IDisposable
{
    private static readonly TimeSpan PeerTimeout =
        TimeSpan.FromSeconds(5);

    private const int MaximumMessageSize = 8 * 1024 * 1024;
    private const int MaximumPeers = 256;
    private const int MaximumDiscoveryCount = 128;

    private readonly BlockChain _blockChain;
    private readonly TransactionPool _transactionPool;
    private readonly TcpListener _listener;

    private readonly int _localPort;
    private readonly string _advertisedHost;

    private readonly List<PeerNode> _peers = new();
    private readonly object _peerLock = new();

    private readonly object _blockProcessingLock = new();
    private readonly object _transactionProcessingLock = new();

    private readonly CancellationTokenSource _cancellation = new();

    private readonly ConcurrentDictionary<string, byte> _seenBlocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _seenTransactions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentQueue<string> _seenBlockOrder = new();
    private readonly ConcurrentQueue<string> _seenTransactionOrder = new();

    private readonly object _clientTaskLock = new();
    private readonly HashSet<Task> _clientTasks = new();

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private Task? _listenTask;
    private bool _disposed;

    public event Action? StateChanged;

    public string AdvertisedHost => _advertisedHost;

    public int LocalPort => _localPort;

    public P2PService(
        BlockChain blockChain,
        int port,
        TransactionPool transactionPool,
        string? advertisedHost = null)
    {
        _blockChain = blockChain ??
            throw new ArgumentNullException(nameof(blockChain));

        _transactionPool = transactionPool ??
            throw new ArgumentNullException(nameof(transactionPool));

        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        _localPort = port;

        _advertisedHost = NormalizeHost(
            string.IsNullOrWhiteSpace(advertisedHost)
                ? DetectLocalAddress()
                : advertisedHost
        );

        if (!IsValidHost(_advertisedHost))
        {
            throw new ArgumentException(
                "Invalid advertised IP address or hostname.",
                nameof(advertisedHost)
            );
        }

        _listener = new TcpListener(
            IPAddress.Any,
            _localPort
        );

        // Remember existing blockchain items.

        lock (_blockChain.Chain)
        {
            foreach (var block in _blockChain.Chain)
            {
                RememberSeenBlock(block.Hash);

                foreach (var transaction in block.Transactions)
                    RememberSeenTransaction(transaction.Id);
            }
        }

        // Remember existing Mempool items.

        foreach (var transaction in _transactionPool.Transactions)
            RememberSeenTransaction(transaction.Id);
    }

    // ============================================================
    // PEER MANAGEMENT
    // ============================================================

    public bool TryAddPeer(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (port is < 1 or > 65535)
            return false;

        host = NormalizeHost(host);

        if (!IsValidHost(host))
            return false;

        if (IsOwnEndpoint(host, port))
            return false;

        lock (_peerLock)
        {
            if (_peers.Any(peer =>
                    peer.Port == port &&
                    string.Equals(
                        peer.Ip,
                        host,
                        StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (_peers.Count >= MaximumPeers)
                return false;

            _peers.Add(new PeerNode
            {
                Ip = host,
                Port = port,
                IsOnline = false
            });
        }

        NotifyStateChanged();

        return true;
    }

    public void AddPeer(string ip, string port)
    {
        if (!int.TryParse(
                port,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedPort))
        {
            return;
        }

        TryAddPeer(ip, parsedPort);
    }

    public void RestorePeers(IEnumerable<PeerNode> peers)
    {
        if (peers is null)
            return;

        foreach (var peer in peers)
        {
            if (peer is null)
                continue;

            TryAddPeer(peer.Ip, peer.Port);
        }
    }

    public IReadOnlyList<PeerNode> GetPeerSnapshot()
    {
        lock (_peerLock)
        {
            return _peers
                .Select(peer => new PeerNode
                {
                    Ip = peer.Ip,
                    Port = peer.Port,
                    IsOnline = peer.IsOnline,
                    LatencyMilliseconds = peer.LatencyMilliseconds
                })
                .ToList();
        }
    }

    private void UpdatePeerStatus(
        PeerNode peer,
        bool isOnline,
        double? latencyMilliseconds = null)
    {
        bool changed = false;

        lock (_peerLock)
        {
            var storedPeer = _peers.FirstOrDefault(item =>
                item.Port == peer.Port &&
                string.Equals(
                    item.Ip,
                    peer.Ip,
                    StringComparison.OrdinalIgnoreCase));

            if (storedPeer is null)
                return;

            if (storedPeer.IsOnline != isOnline)
                changed = true;

            storedPeer.IsOnline = isOnline;

            if (latencyMilliseconds.HasValue)
            {
                storedPeer.LatencyMilliseconds =
                    latencyMilliseconds.Value;
            }
        }

        if (changed)
            NotifyStateChanged();
    }

    private bool IsOwnEndpoint(string host, int port)
    {
        if (port != _localPort)
            return false;

        if (string.Equals(
                host,
                _advertisedHost,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            if (string.Equals(
                    host,
                    "localhost",
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        else if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            var localAddresses = Dns.GetHostAddresses(
                Dns.GetHostName()
            );

            var remoteAddresses = Dns.GetHostAddresses(host);

            return remoteAddresses.Any(remote =>
                localAddresses.Any(local =>
                    local.Equals(remote)));
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (host.Length > 253 || host.Any(char.IsWhiteSpace))
            return false;

        if (IPAddress.TryParse(host, out var address))
        {
            return !address.Equals(IPAddress.Any) &&
                   !address.Equals(IPAddress.IPv6Any);
        }

        return Uri.CheckHostName(host) == UriHostNameType.Dns;
    }

    private static string NormalizeHost(string host)
    {
        host = host.Trim();

        if (IPAddress.TryParse(host, out var address))
            return address.ToString();

        return host.TrimEnd('.').ToLowerInvariant();
    }

    private static string DetectLocalAddress()
    {
        try
        {
            var addresses = Dns.GetHostAddresses(
                Dns.GetHostName()
            );

            var ipv4 = addresses.FirstOrDefault(address =>
                address.AddressFamily == AddressFamily.InterNetwork &&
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

    // ============================================================
    // LISTENER
    // ============================================================

    public void StartListening()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(P2PService));

        if (_listenTask is not null)
            return;

        _listener.Start();

        Console.WriteLine(
            $"[P2P] Listening on 0.0.0.0:{_localPort}"
        );

        Console.WriteLine(
            $"[P2P] Advertised endpoint: {_advertisedHost}:{_localPort}"
        );

        _listenTask = Task.Run(ListenAsync);
    }

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(
                    _cancellation.Token
                );

                client.NoDelay = true;

                TrackClient(client);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (
                _cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                if (!_cancellation.IsCancellationRequested)
                {
                    Console.WriteLine(
                        $"[P2P] Listener error: {exception.Message}"
                    );

                    try
                    {
                        await Task.Delay(
                            250,
                            _cancellation.Token
                        );
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
    }

    private void TrackClient(TcpClient client)
    {
        var task = Task.Run(
            () => HandleClientAsync(client)
        );

        lock (_clientTaskLock)
            _clientTasks.Add(task);

        _ = task.ContinueWith(
            completedTask =>
            {
                lock (_clientTaskLock)
                    _clientTasks.Remove(completedTask);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();

                var request = await ReadMessageAsync(
                    stream,
                    _cancellation.Token
                );

                var result = ProcessMessage(request);

                await WriteMessageAsync(
                    stream,
                    result.Response,
                    _cancellation.Token
                );

                // Send ACK before relaying the item.

                if (result.RelayType is not null &&
                    result.RelayData is not null)
                {
                    await SendMessageToAllPeersAsync(
                        result.RelayType,
                        result.RelayData
                    );
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown or timeout.
            }
            catch (IOException)
            {
                // Remote peer disconnected.
            }
            catch (SocketException)
            {
                // Remote peer disconnected.
            }
            catch (JsonException exception)
            {
                Console.WriteLine(
                    $"[P2P] Invalid network message: {exception.Message}"
                );
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    $"[P2P] Client error: {exception.Message}"
                );
            }
        }
    }

    // ============================================================
    // NETWORK MESSAGE PROCESSING
    // ============================================================

    private ProcessResult ProcessMessage(NetworkMessage message)
    {
        if (message is null ||
            string.IsNullOrWhiteSpace(message.Type))
        {
            return new ProcessResult(
                CreateMessage("NACK", "Invalid message.")
            );
        }

        try
        {
            switch (message.Type.ToUpperInvariant())
            {
                case "PING":
                {
                    return new ProcessResult(
                        CreateMessage("PONG", "Alive.")
                    );
                }

                case "PONG":
                case "ACK":
                case "NACK":
                {
                    return new ProcessResult(
                        CreateMessage("ACK", true)
                    );
                }

                case "GET_CHAIN":
                {
                    return new ProcessResult(
                        CreateMessage("CHAIN", CreateChainPayload())
                    );
                }

                case "CHAIN":
                {
                    var payload = Deserialize<ChainPayload>(
                        message.Data
                    );

                    if (payload is null)
                    {
                        return new ProcessResult(
                            CreateMessage("NACK", "Invalid chain payload.")
                        );
                    }

                    if (!TryApplyChainPayload(
                            payload,
                            out var chainError))
                    {
                        return new ProcessResult(
                            CreateMessage("NACK", chainError)
                        );
                    }

                    return new ProcessResult(
                        CreateMessage("ACK", true)
                    );
                }

                case "GET_PEERS":
                {
                    return new ProcessResult(
                        CreateMessage("PEERS", GetPeerSnapshot())
                    );
                }

                case "PEERS":
                {
                    return new ProcessResult(
                        CreateMessage("ACK", true)
                    );
                }

                case "GET_MEMPOOL":
                {
                    return new ProcessResult(
                        CreateMessage(
                            "MEMPOOL",
                            _transactionPool.Transactions.ToList()
                        )
                    );
                }

                case "MEMPOOL":
                {
                    var transactions = Deserialize<List<Transaction>>(
                        message.Data
                    );

                    if (transactions is null)
                    {
                        return new ProcessResult(
                            CreateMessage("NACK", "Invalid Mempool payload.")
                        );
                    }

                    MergeMempool(transactions);

                    return new ProcessResult(
                        CreateMessage("ACK", true)
                    );
                }

                case "ANNOUNCE_PEER":
                {
                    var announcement = Deserialize<PeerNode>(
                        message.Data
                    );

                    if (announcement is not null)
                    {
                        bool added = TryAddPeer(
                            announcement.Ip,
                            announcement.Port
                        );

                        if (added)
                        {
                            Console.WriteLine(
                                $"[P2P] Discovered peer: " +
                                $"{announcement.Ip}:{announcement.Port}"
                            );
                        }
                    }

                    return new ProcessResult(
                        CreateMessage("ACK", true)
                    );
                }

                case "GET_MERKLE_PROOF":
                {
                    var transactionId = Deserialize<string>(
                        message.Data
                    );

                    if (string.IsNullOrWhiteSpace(transactionId))
                    {
                        return new ProcessResult(
                            CreateMessage(
                                "MERKLE_PROOF",
                                new MerkleProofNetworkResponse
                                {
                                    Status = "NOT_FOUND",
                                    Message = "Transaction ID is missing."
                                }
                            )
                        );
                    }

                    var proofResponse = FindMerkleProof(transactionId);

                    return new ProcessResult(
                        CreateMessage(
                            "MERKLE_PROOF",
                            proofResponse
                        )
                    );
                }

                case "TRANSACTION":
                {
                    return ProcessIncomingTransaction(message.Data);
                }

                case "BLOCK":
                {
                    return ProcessIncomingBlock(message.Data);
                }

                default:
                {
                    return new ProcessResult(
                        CreateMessage(
                            "NACK",
                            $"Unknown message type: {message.Type}"
                        )
                    );
                }
            }
        }
        catch (Exception exception)
        {
            return new ProcessResult(
                CreateMessage("NACK", exception.Message)
            );
        }
    }

    // ============================================================
    // MERKLE PROOF REQUEST HANDLER
    // ============================================================

    private MerkleProofNetworkResponse FindMerkleProof(
        string transactionId)
    {
        lock (_blockChain.Chain)
        {
            // Never serve a proof from an invalid local blockchain.

            if (!_blockChain.IsChainValid())
            {
                return new MerkleProofNetworkResponse
                {
                    Status = "INVALID_CHAIN",
                    Message = "This node's blockchain is invalid."
                };
            }

            for (int i = 0; i < _blockChain.Chain.Count; i++)
            {
                var block = _blockChain.Chain[i];

                var transaction = block.Transactions.FirstOrDefault(
                    item => string.Equals(
                        item.Id,
                        transactionId,
                        StringComparison.Ordinal)
                );

                if (transaction is null)
                    continue;

                var proof = _blockChain.GetTransactionProof(
                    transactionId
                );

                return new MerkleProofNetworkResponse
                {
                    Status = "CONFIRMED",

                    Transaction = transaction,

                    BlockIndex = block.Index,

                    BlockHash = block.Hash,

                    MerkleRoot = block.MerkleRoot,

                    Confirmations =
                        _blockChain.Chain.Count - block.Index,

                    Proof = proof?.ToList() ?? new List<MerkleProofStep>(),

                    Message = "Transaction found in blockchain."
                };
            }
        }

        // Only check Mempool if the transaction was not confirmed.

        var pendingTransaction = _transactionPool.Transactions
            .FirstOrDefault(item =>
                string.Equals(
                    item.Id,
                    transactionId,
                    StringComparison.Ordinal));

        if (pendingTransaction is not null)
        {
            return new MerkleProofNetworkResponse
            {
                Status = "PENDING",
                Transaction = pendingTransaction,
                Message = "Transaction is in Mempool. Merkle Proof is not available."
            };
        }

        return new MerkleProofNetworkResponse
        {
            Status = "NOT_FOUND",
            Message = "Transaction was not found in blockchain or Mempool."
        };
    }

    // ============================================================
    // REQUEST MERKLE PROOF FROM REMOTE PEERS
    // ============================================================

    public async Task<RemoteMerkleProofLookupResult?>
        RequestMerkleProofFromPeersAsync(string transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
            return null;

        var peers = GetPeerSnapshot();

        RemoteMerkleProofLookupResult? pendingResult = null;
        RemoteMerkleProofLookupResult? notFoundResult = null;

        foreach (var peer in peers)
        {
            try
            {
                var response = await SendRequestAsync(
                    peer,
                    "GET_MERKLE_PROOF",
                    transactionId
                );

                if (!response.Type.Equals(
                        "MERKLE_PROOF",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var proofResponse =
                    Deserialize<MerkleProofNetworkResponse>(
                        response.Data
                    );

                if (proofResponse is null)
                    continue;

                var result = new RemoteMerkleProofLookupResult(
                    peer,
                    proofResponse
                );

                UpdatePeerStatus(peer, true);

                if (proofResponse.Status.Equals(
                        "CONFIRMED",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return result;
                }

                if (proofResponse.Status.Equals(
                        "PENDING",
                        StringComparison.OrdinalIgnoreCase))
                {
                    pendingResult ??= result;
                    continue;
                }

                if (proofResponse.Status.Equals(
                        "NOT_FOUND",
                        StringComparison.OrdinalIgnoreCase))
                {
                    notFoundResult ??= result;
                }
            }
            catch (Exception exception) when (
                exception is IOException ||
                exception is SocketException ||
                exception is OperationCanceledException ||
                exception is JsonException ||
                exception is InvalidOperationException)
            {
                UpdatePeerStatus(peer, false);

                Console.WriteLine(
                    $"[P2P] Merkle request to " +
                    $"{peer.Ip}:{peer.Port} failed: {exception.Message}"
                );
            }
        }

        return pendingResult ?? notFoundResult;
    }

    // ============================================================
    // INCOMING TRANSACTIONS
    // ============================================================

    private ProcessResult ProcessIncomingTransaction(JsonElement data)
    {
        var transaction = Deserialize<Transaction>(data);

        if (transaction is null ||
            string.IsNullOrWhiteSpace(transaction.Id))
        {
            return new ProcessResult(
                CreateMessage("NACK", "Invalid transaction.")
            );
        }

        lock (_transactionProcessingLock)
        {
            if (_seenTransactions.ContainsKey(transaction.Id))
            {
                return new ProcessResult(
                    CreateMessage("ACK", true)
                );
            }

            bool accepted;
            bool alreadyKnown;

            lock (_blockChain.Chain)
            {
                var confirmedIds = _blockChain.Chain
                    .SelectMany(block => block.Transactions)
                    .Select(item => item.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                alreadyKnown = confirmedIds.Contains(transaction.Id) ||
                    _transactionPool.Transactions.Any(item =>
                        string.Equals(
                            item.Id,
                            transaction.Id,
                            StringComparison.OrdinalIgnoreCase));

                if (alreadyKnown)
                {
                    accepted = true;
                }
                else
                {
                    accepted = _transactionPool.TryAdd(
                        transaction,
                        _blockChain.GetBalances(),
                        out _
                    );
                }
            }

            if (!accepted)
            {
                return new ProcessResult(
                    CreateMessage(
                        "NACK",
                        "Transaction rejected by Mempool validation."
                    )
                );
            }

            RememberSeenTransaction(transaction.Id);

            if (alreadyKnown)
            {
                return new ProcessResult(
                    CreateMessage("ACK", true)
                );
            }

            Console.WriteLine(
                $"[P2P] New transaction received: {transaction.Id}"
            );

            NotifyStateChanged();

            return new ProcessResult(
                CreateMessage("ACK", true),
                "TRANSACTION",
                transaction
            );
        }
    }

    // ============================================================
    // INCOMING BLOCKS
    // ============================================================

    private ProcessResult ProcessIncomingBlock(JsonElement data)
    {
        var block = Deserialize<Block>(data);

        if (block is null ||
            string.IsNullOrWhiteSpace(block.Hash))
        {
            return new ProcessResult(
                CreateMessage("NACK", "Invalid block.")
            );
        }

        lock (_blockProcessingLock)
        {
            if (_seenBlocks.ContainsKey(block.Hash))
            {
                return new ProcessResult(
                    CreateMessage("ACK", true)
                );
            }

            bool alreadyKnown;
            bool accepted;
            string reason = string.Empty;

            lock (_blockChain.Chain)
            {
                alreadyKnown = _blockChain.Chain.Any(item =>
                    string.Equals(
                        item.Hash,
                        block.Hash,
                        StringComparison.OrdinalIgnoreCase));

                if (alreadyKnown)
                {
                    accepted = true;
                }
                else
                {
                    accepted = _blockChain.TryAddBlock(
                        block,
                        out reason
                    );
                }
            }

            if (!accepted)
            {
                return new ProcessResult(
                    CreateMessage(
                        "NACK",
                        string.IsNullOrWhiteSpace(reason)
                            ? "Block rejected."
                            : reason
                    )
                );
            }

            RememberSeenBlock(block.Hash);

            if (alreadyKnown)
            {
                return new ProcessResult(
                    CreateMessage("ACK", true)
                );
            }

            RevalidateMempool();

            Console.WriteLine(
                $"[P2P] New block received: #{block.Index}"
            );

            NotifyStateChanged();

            return new ProcessResult(
                CreateMessage("ACK", true),
                "BLOCK",
                block
            );
        }
    }

    // ============================================================
    // CHAIN SYNCHRONIZATION
    // ============================================================

    private ChainPayload CreateChainPayload()
    {
        lock (_blockChain.Chain)
        {
            return new ChainPayload
            {
                Difficulty = _blockChain.Difficulty,
                Blocks = _blockChain.Chain.ToList()
            };
        }
    }

    private bool TryApplyChainPayload(
        ChainPayload payload,
        out string error)
    {
        error = string.Empty;

        if (payload.Blocks is null ||
            payload.Blocks.Count == 0)
        {
            error = "Empty chain.";
            return false;
        }

        bool changed;

        lock (_blockChain.Chain)
        {
            var currentChain = _blockChain.Chain;

            bool sameChain =
                currentChain.Count == payload.Blocks.Count &&
                string.Equals(
                    currentChain.LastOrDefault()?.Hash,
                    payload.Blocks.LastOrDefault()?.Hash,
                    StringComparison.OrdinalIgnoreCase);

            if (sameChain)
                return true;

            if (payload.Blocks.Count < currentChain.Count)
            {
                // A shorter chain may still have greater work if its
                // difficulty is higher, so let BlockChain compare it.
            }

            changed = _blockChain.TrySynchronizeChain(
                payload.Blocks,
                payload.Difficulty,
                out error
            );
        }

        if (!changed)
            return false;

        RememberChainEntries(payload.Blocks);

        RevalidateMempool();

        Console.WriteLine(
            $"[P2P] Blockchain synchronized. Blocks: {payload.Blocks.Count}"
        );

        NotifyStateChanged();

        return true;
    }

    private void RememberChainEntries(IEnumerable<Block> blocks)
    {
        foreach (var block in blocks)
        {
            RememberSeenBlock(block.Hash);

            foreach (var transaction in block.Transactions)
                RememberSeenTransaction(transaction.Id);
        }
    }

    private void RevalidateMempool()
    {
        lock (_blockChain.Chain)
        {
            var confirmedIds = _blockChain.Chain
                .SelectMany(block => block.Transactions)
                .Select(transaction => transaction.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var rejected = _transactionPool.Revalidate(
                _blockChain.GetBalances(),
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

    private void MergeMempool(IEnumerable<Transaction> incoming)
    {
        int previousCount = _transactionPool.Transactions.Count;

        lock (_blockChain.Chain)
        {
            var confirmedIds = _blockChain.Chain
                .SelectMany(block => block.Transactions)
                .Select(transaction => transaction.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var combined = _transactionPool.Transactions
                .Concat(incoming)
                .Where(transaction =>
                    transaction is not null &&
                    !confirmedIds.Contains(transaction.Id))
                .GroupBy(
                    transaction => transaction.Id,
                    StringComparer.OrdinalIgnoreCase
                )
                .Select(group => group.First())
                .ToList();

            var rejected = _transactionPool.Restore(
                combined,
                _blockChain.GetBalances(),
                confirmedIds
            );

            Console.WriteLine(
                $"[P2P] Mempool synchronized. " +
                $"Transactions: {_transactionPool.Transactions.Count}, " +
                $"rejected: {rejected.Count}"
            );
        }

        if (_transactionPool.Transactions.Count != previousCount)
            NotifyStateChanged();
    }

    // ============================================================
    // NETWORK DISCOVERY
    // ============================================================

    public async Task BootstrapAsync()
    {
        await CheckPeersAsync();
    }

    public async Task CheckPeersAsync()
    {
        var queue = new Queue<PeerNode>(
            GetPeerSnapshot()
        );

        var visited = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase
        );

        int processed = 0;

        while (queue.Count > 0 &&
               processed < MaximumDiscoveryCount &&
               !_cancellation.IsCancellationRequested)
        {
            var peer = queue.Dequeue();

            var key = $"{peer.Ip}:{peer.Port}";

            if (!visited.Add(key))
                continue;

            var stopwatch = Stopwatch.StartNew();

            try
            {
                var ping = await SendRequestAsync(
                    peer,
                    "PING",
                    null
                );

                if (!string.Equals(
                        ping.Type,
                        "PONG",
                        StringComparison.OrdinalIgnoreCase))
                {
                    UpdatePeerStatus(peer, false);
                    continue;
                }

                stopwatch.Stop();

                UpdatePeerStatus(
                    peer,
                    true,
                    stopwatch.Elapsed.TotalMilliseconds
                );

                Console.WriteLine(
                    $"[P2P] Online: {peer.Ip}:{peer.Port}"
                );

                await SynchronizePeerAsync(peer);

                await AnnounceSelfAsync(peer);

                processed++;

                foreach (var discoveredPeer in GetPeerSnapshot())
                {
                    var discoveredKey =
                        $"{discoveredPeer.Ip}:{discoveredPeer.Port}";

                    if (!visited.Contains(discoveredKey))
                        queue.Enqueue(discoveredPeer);
                }
            }
            catch (Exception exception) when (
                exception is IOException ||
                exception is SocketException ||
                exception is OperationCanceledException ||
                exception is JsonException ||
                exception is InvalidOperationException)
            {
                UpdatePeerStatus(peer, false);

                Console.WriteLine(
                    $"[P2P] Peer unavailable: " +
                    $"{peer.Ip}:{peer.Port} ({exception.Message})"
                );
            }
        }

        Console.WriteLine(
            $"[P2P] Discovery completed. " +
            $"Known peers: {GetPeerSnapshot().Count}, " +
            $"checked: {processed}"
        );
    }

    private async Task AnnounceSelfAsync(PeerNode peer)
    {
        var announcement = new PeerNode
        {
            Ip = _advertisedHost,
            Port = _localPort,
            IsOnline = true
        };

        try
        {
            var response = await SendRequestAsync(
                peer,
                "ANNOUNCE_PEER",
                announcement
            );

            if (response.Type.Equals(
                    "ACK",
                    StringComparison.OrdinalIgnoreCase))
            {
                UpdatePeerStatus(peer, true);
            }
        }
        catch
        {
            UpdatePeerStatus(peer, false);
        }
    }

    // ============================================================
    // PEER SYNCHRONIZATION
    // ============================================================

    private async Task SynchronizePeerAsync(PeerNode peer)
    {
        // 1. Blockchain.

        var chainResponse = await SendRequestAsync(
            peer,
            "GET_CHAIN",
            null
        );

        if (chainResponse.Type.Equals(
                "CHAIN",
                StringComparison.OrdinalIgnoreCase))
        {
            var remotePayload = Deserialize<ChainPayload>(
                chainResponse.Data
            );

            if (remotePayload?.Blocks is { Count: > 0 })
            {
                TryApplyChainPayload(
                    remotePayload,
                    out _
                );

                var currentPayload = CreateChainPayload();

                bool differentTips = !string.Equals(
                    currentPayload.Blocks.LastOrDefault()?.Hash,
                    remotePayload.Blocks.LastOrDefault()?.Hash,
                    StringComparison.OrdinalIgnoreCase
                );

                if (differentTips)
                {
                    await SendRequestAsync(
                        peer,
                        "CHAIN",
                        currentPayload
                    );
                }
            }
        }

        // 2. Peer list.

        var peersResponse = await SendRequestAsync(
            peer,
            "GET_PEERS",
            null
        );

        if (peersResponse.Type.Equals(
                "PEERS",
                StringComparison.OrdinalIgnoreCase))
        {
            var remotePeers = Deserialize<List<PeerNode>>(
                peersResponse.Data
            );

            if (remotePeers is not null)
            {
                foreach (var remotePeer in remotePeers)
                {
                    if (remotePeer is null)
                        continue;

                    TryAddPeer(
                        remotePeer.Ip,
                        remotePeer.Port
                    );
                }
            }
        }

        // 3. Mempool.

        var mempoolResponse = await SendRequestAsync(
            peer,
            "GET_MEMPOOL",
            null
        );

        if (mempoolResponse.Type.Equals(
                "MEMPOOL",
                StringComparison.OrdinalIgnoreCase))
        {
            var remoteTransactions = Deserialize<List<Transaction>>(
                mempoolResponse.Data
            );

            if (remoteTransactions is not null)
                MergeMempool(remoteTransactions);
        }
    }

    // ============================================================
    // BROADCAST
    // ============================================================

    public async Task BroadcastTransactionAsync(
        Transaction transaction)
    {
        if (transaction is null ||
            string.IsNullOrWhiteSpace(transaction.Id))
        {
            return;
        }

        if (!RememberSeenTransaction(transaction.Id))
            return;

        await SendMessageToAllPeersAsync(
            "TRANSACTION",
            transaction
        );
    }

    public async Task BroadcastBlockAsync(Block block)
    {
        if (block is null ||
            string.IsNullOrWhiteSpace(block.Hash))
        {
            return;
        }

        if (!RememberSeenBlock(block.Hash))
            return;

        RememberChainEntries(new[] { block });

        await SendMessageToAllPeersAsync(
            "BLOCK",
            block
        );
    }

    public async Task SendBroadcastAsync<T>(
        string type,
        T data)
    {
        var normalizedType = type.ToUpperInvariant();

        if (normalizedType == "BLOCK" &&
            data is Block block)
        {
            await BroadcastBlockAsync(block);
            return;
        }

        if (normalizedType == "TRANSACTION" &&
            data is Transaction transaction)
        {
            await BroadcastTransactionAsync(transaction);
            return;
        }

        await SendMessageToAllPeersAsync(
            normalizedType,
            data
        );
    }

    private async Task SendMessageToAllPeersAsync(
        string type,
        object? data)
    {
        var peers = GetPeerSnapshot();

        if (peers.Count == 0)
        {
            Console.WriteLine(
                "[P2P] No peers available for broadcast."
            );

            return;
        }

        var tasks = peers.Select(async peer =>
        {
            try
            {
                var response = await SendRequestAsync(
                    peer,
                    type,
                    data
                );

                bool acknowledged =
                    response.Type.Equals(
                        "ACK",
                        StringComparison.OrdinalIgnoreCase) ||
                    response.Type.Equals(
                        "PONG",
                        StringComparison.OrdinalIgnoreCase);

                UpdatePeerStatus(peer, acknowledged);

                if (!acknowledged)
                {
                    Console.WriteLine(
                        $"[P2P] {peer.Ip}:{peer.Port} rejected {type}."
                    );
                }
            }
            catch (Exception exception)
            {
                UpdatePeerStatus(peer, false);

                Console.WriteLine(
                    $"[P2P] Send to {peer.Ip}:{peer.Port} failed: " +
                    exception.Message
                );
            }
        });

        await Task.WhenAll(tasks);
    }

    // ============================================================
    // TCP REQUEST
    // ============================================================

    private async Task<NetworkMessage> SendRequestAsync(
        PeerNode peer,
        string type,
        object? data)
    {
        using var timeout = CancellationTokenSource
            .CreateLinkedTokenSource(_cancellation.Token);

        timeout.CancelAfter(PeerTimeout);

        using var client = new TcpClient
        {
            NoDelay = true
        };

        await client.ConnectAsync(
            peer.Ip,
            peer.Port,
            timeout.Token
        );

        using var stream = client.GetStream();

        var message = CreateMessage(type, data);

        await WriteMessageAsync(
            stream,
            message,
            timeout.Token
        );

        return await ReadMessageAsync(
            stream,
            timeout.Token
        );
    }

    // ============================================================
    // MESSAGE FRAMING
    // ============================================================

    private NetworkMessage CreateMessage(
        string type,
        object? data)
    {
        return new NetworkMessage
        {
            Type = type,

            Data = JsonSerializer.SerializeToElement(
                data,
                data?.GetType() ?? typeof(object),
                _jsonOptions
            )
        };
    }

    private T? Deserialize<T>(JsonElement data)
    {
        if (data.ValueKind is
            JsonValueKind.Null or
            JsonValueKind.Undefined)
        {
            return default;
        }

        return data.Deserialize<T>(_jsonOptions);
    }

    private async Task WriteMessageAsync(
        NetworkStream stream,
        NetworkMessage message,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            message,
            _jsonOptions
        );

        if (payload.Length <= 0 ||
            payload.Length > MaximumMessageSize)
        {
            throw new IOException(
                "Network message is too large."
            );
        }

        var header = new byte[4];

        BinaryPrimitives.WriteInt32BigEndian(
            header,
            payload.Length
        );

        await stream.WriteAsync(
            header.AsMemory(),
            cancellationToken
        );

        await stream.WriteAsync(
            payload.AsMemory(),
            cancellationToken
        );

        await stream.FlushAsync(cancellationToken);
    }

    private async Task<NetworkMessage> ReadMessageAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[4];

        await stream.ReadExactlyAsync(
            header.AsMemory(),
            cancellationToken
        );

        int length = BinaryPrimitives.ReadInt32BigEndian(
            header
        );

        if (length <= 0 ||
            length > MaximumMessageSize)
        {
            throw new IOException(
                "Invalid network message length."
            );
        }

        var payload = new byte[length];

        await stream.ReadExactlyAsync(
            payload.AsMemory(),
            cancellationToken
        );

        var message = JsonSerializer.Deserialize<NetworkMessage>(
            payload,
            _jsonOptions
        );

        return message ??
            throw new IOException("Empty network message.");
    }

    // ============================================================
    // DUPLICATE PROTECTION
    // ============================================================

    private bool RememberSeenBlock(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
            return false;

        if (!_seenBlocks.TryAdd(hash, 0))
            return false;

        _seenBlockOrder.Enqueue(hash);

        TrimSeenCache(
            _seenBlocks,
            _seenBlockOrder
        );

        return true;
    }

    private bool RememberSeenTransaction(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        if (!_seenTransactions.TryAdd(id, 0))
            return false;

        _seenTransactionOrder.Enqueue(id);

        TrimSeenCache(
            _seenTransactions,
            _seenTransactionOrder
        );

        return true;
    }

    private static void TrimSeenCache(
        ConcurrentDictionary<string, byte> dictionary,
        ConcurrentQueue<string> queue)
    {
        const int maximumEntries = 50_000;

        while (dictionary.Count > maximumEntries &&
               queue.TryDequeue(out var oldest))
        {
            dictionary.TryRemove(oldest, out _);
        }
    }

    // ============================================================
    // STATE CHANGE NOTIFICATION
    // ============================================================

    private void NotifyStateChanged()
    {
        var handlers = StateChanged;

        if (handlers is null)
            return;

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    $"[P2P] State notification error: {exception.Message}"
                );
            }
        }
    }

    // ============================================================
    // DISPOSAL
    // ============================================================

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        _cancellation.Cancel();

        try
        {
            _listener.Stop();
        }
        catch
        {
            // Listener may already be stopped.
        }

        try
        {
            _listenTask?.Wait(
                TimeSpan.FromSeconds(2)
            );
        }
        catch
        {
            // Ignore shutdown exceptions.
        }

        Task[] activeTasks;

        lock (_clientTaskLock)
            activeTasks = _clientTasks.ToArray();

        try
        {
            Task.WaitAll(
                activeTasks,
                TimeSpan.FromSeconds(2)
            );
        }
        catch
        {
            // Connections are cancelled during shutdown.
        }

        _cancellation.Dispose();
    }

    private sealed record ProcessResult(
        NetworkMessage Response,
        string? RelayType = null,
        object? RelayData = null);
}