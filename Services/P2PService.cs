
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BlockChainP33;

public sealed class P2PService : IDisposable
{
    private static readonly TimeSpan PeerTimeout =
        TimeSpan.FromSeconds(5);

    private readonly BlockChain _blockChain;
    private readonly TransactionPool _transactionPool;
    private readonly TcpListener _listener;

    private readonly List<PeerNode> _peers = new();
    private readonly object _peerLock = new();

    private readonly CancellationTokenSource _cancellation = new();

    private Task? _listenTask;
    private bool _disposed;

    public event Action? StateChanged;

    public P2PService(
        BlockChain blockChain,
        int port,
        TransactionPool transactionPool)
    {
        ArgumentNullException.ThrowIfNull(blockChain);
        ArgumentNullException.ThrowIfNull(transactionPool);

        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        _blockChain = blockChain;
        _transactionPool = transactionPool;

        _listener = new TcpListener(IPAddress.Any, port);
    }

    // ============================================================
    // PEER MANAGEMENT
    // ============================================================

    public void AddPeer(string ip, string port)
    {
        if (!IPAddress.TryParse(ip, out var parsedIp))
            throw new ArgumentException("Invalid peer IP.", nameof(ip));

        if (!int.TryParse(port, out var parsedPort) ||
            parsedPort is < 1 or > 65535)
        {
            throw new ArgumentException("Invalid peer port.", nameof(port));
        }

        string normalizedIp = parsedIp.ToString();

        bool added = false;

        lock (_peerLock)
        {
            bool isSelf = IsOwnEndpoint(normalizedIp, parsedPort);

            bool exists = _peers.Any(peer =>
                peer.Port == parsedPort &&
                string.Equals(
                    peer.Ip,
                    normalizedIp,
                    StringComparison.OrdinalIgnoreCase
                ));

            if (!isSelf && !exists)
            {
                _peers.Add(new PeerNode
                {
                    Ip = normalizedIp,
                    Port = parsedPort,
                    IsOnline = false
                });

                added = true;
            }
        }

        if (added)
        {
            Console.WriteLine(
                $"[P2P] New peer added: {normalizedIp}:{parsedPort}"
            );

            StateChanged?.Invoke();
        }
    }

    private bool IsOwnEndpoint(string ip, int port)
    {
        var localEndpoint = (IPEndPoint)_listener.LocalEndpoint;

        if (localEndpoint.Port != port)
            return false;

        if (!IPAddress.TryParse(ip, out var address))
            return false;

        return IPAddress.IsLoopback(address) ||
               address.Equals(IPAddress.Any) ||
               address.Equals(IPAddress.IPv6Any);
    }

    public IReadOnlyList<PeerNode> GetPeerSnapshot()
    {
        lock (_peerLock)
        {
            return _peers.Select(peer => new PeerNode
            {
                Ip = peer.Ip,
                Port = peer.Port,
                IsOnline = peer.IsOnline,
                LatencyMilliseconds = peer.LatencyMilliseconds
            }).ToList();
        }
    }

    public void RestorePeers(IEnumerable<PeerNode> peers)
    {
        if (peers is null)
            return;

        foreach (var peer in peers)
        {
            if (peer is null)
                continue;

            try
            {
                AddPeer(peer.Ip, peer.Port.ToString());
            }
            catch (ArgumentException exception)
            {
                Console.WriteLine(
                    $"[P2P] Invalid saved peer: {exception.Message}"
                );
            }
        }
    }

    private void UpdatePeerStatus(
        string ip,
        int port,
        bool isOnline,
        double? latency)
    {
        bool changed = false;

        lock (_peerLock)
        {
            var peer = _peers.FirstOrDefault(item =>
                item.Port == port &&
                string.Equals(
                    item.Ip,
                    ip,
                    StringComparison.OrdinalIgnoreCase
                ));

            if (peer is null)
                return;

            changed =
                peer.IsOnline != isOnline ||
                peer.LatencyMilliseconds != latency;

            peer.IsOnline = isOnline;
            peer.LatencyMilliseconds = latency;
        }

        if (changed)
            StateChanged?.Invoke();
    }

    // ============================================================
    // START LISTENER
    // ============================================================

    public void StartListening()
    {
        if (_listenTask is not null)
            return;

        _listener.Start();

        _listenTask = Task.Run(ListenAsync);

        Console.WriteLine("[P2P] Listener started.");
    }

    // ============================================================
    // BROADCAST
    // ============================================================

    public async Task SendBroadcastAsync<T>(
        string type,
        T data)
    {
        var peers = GetPeerSnapshot();

        foreach (var peer in peers)
        {
            try
            {
                var response = await SendRequestAsync(
                    peer,
                    type,
                    data
                );

                bool accepted =
                    response?.Type == "ACK" &&
                    response.Data.ValueKind == JsonValueKind.True;

                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    accepted,
                    null
                );

                if (accepted)
                {
                    Console.WriteLine(
                        $"[P2P] Sent {type} to {peer.Ip}:{peer.Port}."
                    );
                }
                else
                {
                    Console.WriteLine(
                        $"[P2P] {peer.Ip}:{peer.Port} rejected {type}."
                    );
                }
            }
            catch (Exception exception) when (
                exception is IOException or
                SocketException or
                OperationCanceledException or
                JsonException or
                InvalidOperationException)
            {
                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    false,
                    null
                );

                Console.WriteLine(
                    $"[P2P] Peer {peer.Ip}:{peer.Port} OFFLINE: " +
                    exception.Message
                );
            }
        }

        Console.WriteLine("[P2P] Broadcast completed.");
    }

    // ============================================================
    // SEND REQUEST
    // ============================================================

    private async Task<NetworkMessage?> SendRequestAsync(
        PeerNode peer,
        string type,
        object data)
    {
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(
                _cancellation.Token
            );

        timeout.CancelAfter(PeerTimeout);

        using var client = new TcpClient();

        await client.ConnectAsync(
            peer.Ip,
            peer.Port,
            timeout.Token
        );

        await using var stream = client.GetStream();

        await WriteMessageAsync(
            stream,
            CreateMessage(type, data),
            timeout.Token
        );

        return await ReadMessageAsync(
            stream,
            timeout.Token
        );
    }

    // ============================================================
    // CHECK PEERS
    // ============================================================

    public async Task CheckPeersAsync()
    {
        var peers = GetPeerSnapshot();

        if (peers.Count == 0)
        {
            Console.WriteLine("[P2P] No known peers.");
            return;
        }

        foreach (var peer in peers)
        {
            var stopwatch = Stopwatch.StartNew();

            try
            {
                var response = await SendRequestAsync(
                    peer,
                    "PING",
                    new { SentAtUtc = DateTime.UtcNow }
                );

                if (response?.Type != "PONG")
                    throw new IOException("No PONG response.");

                stopwatch.Stop();

                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    true,
                    stopwatch.Elapsed.TotalMilliseconds
                );

                Console.WriteLine(
                    $"{peer.Ip}:{peer.Port} ONLINE — " +
                    $"{stopwatch.Elapsed.TotalMilliseconds:F2} ms"
                );

                await SynchronizePeerAsync(peer);
            }
            catch (Exception exception) when (
                exception is IOException or
                SocketException or
                OperationCanceledException or
                JsonException or
                InvalidOperationException)
            {
                stopwatch.Stop();

                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    false,
                    null
                );

                Console.WriteLine(
                    $"{peer.Ip}:{peer.Port} OFFLINE — " +
                    exception.Message
                );
            }
        }
    }

    // ============================================================
    // SYNCHRONIZE PEER
    // ============================================================

    private async Task SynchronizePeerAsync(PeerNode peer)
    {
        try
        {
            // 1. BLOCKCHAIN

            var chainResponse = await SendRequestAsync(
                peer,
                "GET_CHAIN",
                new { }
            );

            if (chainResponse?.Type != "CHAIN")
                throw new IOException("Invalid CHAIN response.");

            var remoteChain =
                chainResponse.Data.Deserialize<ChainPayload>();

            if (remoteChain?.Blocks is null ||
                remoteChain.Blocks.Count == 0)
            {
                throw new IOException("Invalid remote blockchain.");
            }

            var localBlocks = _blockChain.GetChainSnapshot();

            if (remoteChain.Blocks.Count > localBlocks.Count)
            {
                bool accepted = _blockChain.TrySynchronizeChain(
                    remoteChain.Blocks,
                    remoteChain.Difficulty,
                    out var reason
                );

                Console.WriteLine($"[SYNC] {reason}");

                if (accepted)
                    StateChanged?.Invoke();
            }
            else if (localBlocks.Count > remoteChain.Blocks.Count)
            {
                bool commonPrefix = true;

                for (int i = 0; i < remoteChain.Blocks.Count; i++)
                {
                    if (localBlocks[i].Hash != remoteChain.Blocks[i].Hash)
                    {
                        commonPrefix = false;
                        break;
                    }
                }

                if (commonPrefix)
                {
                    var payload = new ChainPayload
                    {
                        Difficulty = _blockChain.Difficulty,
                        Blocks = localBlocks
                    };

                    var response = await SendRequestAsync(
                        peer,
                        "CHAIN",
                        payload
                    );

                    if (response?.Type == "ACK")
                    {
                        Console.WriteLine(
                            $"[SYNC] Sent {localBlocks.Count} blocks to " +
                            $"{peer.Ip}:{peer.Port}."
                        );
                    }
                    else
                    {
                        Console.WriteLine("[SYNC] Remote chain rejected.");
                    }
                }
                else
                {
                    Console.WriteLine("[SYNC] Chain conflict detected.");
                }
            }
            else
            {
                bool identical = localBlocks
                    .Zip(remoteChain.Blocks)
                    .All(pair => pair.First.Hash == pair.Second.Hash);

                Console.WriteLine(
                    identical
                        ? "[SYNC] Chains are identical."
                        : "[SYNC] Chain conflict detected."
                );
            }

            // 2. DISCOVER PEERS

            var peersResponse = await SendRequestAsync(
                peer,
                "GET_PEERS",
                new { }
            );

            if (peersResponse?.Type == "PEERS")
            {
                var discovered =
                    peersResponse.Data.Deserialize<List<PeerNode>>()
                    ?? new List<PeerNode>();

                foreach (var discoveredPeer in discovered)
                {
                    if (discoveredPeer is null)
                        continue;

                    try
                    {
                        AddPeer(
                            discoveredPeer.Ip,
                            discoveredPeer.Port.ToString()
                        );
                    }
                    catch (ArgumentException exception)
                    {
                        Console.WriteLine(
                            $"[P2P] Invalid peer: {exception.Message}"
                        );
                    }
                }
            }

            // 3. MEMPOOL

            var mempoolResponse = await SendRequestAsync(
                peer,
                "GET_MEMPOOL",
                new { }
            );

            if (mempoolResponse?.Type == "MEMPOOL")
            {
                var received =
                    mempoolResponse.Data.Deserialize<List<Transaction>>()
                    ?? new List<Transaction>();

                var confirmedIds = _blockChain.Chain
                    .SelectMany(block => block.Transactions)
                    .Select(transaction => transaction.Id)
                    .ToHashSet(StringComparer.Ordinal);

                var combined = _transactionPool.Transactions
                    .Concat(received)
                    .Where(transaction =>
                        transaction is not null &&
                        !confirmedIds.Contains(transaction.Id))
                    .GroupBy(
                        transaction => transaction.Id,
                        StringComparer.Ordinal
                    )
                    .Select(group => group.First())
                    .ToList();

                _transactionPool.Restore(
                    combined,
                    _blockChain.GetBalances(),
                    confirmedIds
                );

                StateChanged?.Invoke();

                Console.WriteLine(
                    $"[SYNC] Mempool synchronized: {combined.Count} transactions."
                );
            }
        }
        catch (Exception exception) when (
            exception is IOException or
            SocketException or
            OperationCanceledException or
            JsonException or
            InvalidOperationException)
        {
            Console.WriteLine(
                $"[SYNC] Failed with {peer.Ip}:{peer.Port}: " +
                exception.Message
            );
        }
    }

    // ============================================================
    // LISTEN
    // ============================================================

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(
                    _cancellation.Token
                );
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

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    // ============================================================
    // HANDLE CLIENT
    // ============================================================

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            try
            {
                using var timeout =
                    CancellationTokenSource.CreateLinkedTokenSource(
                        _cancellation.Token
                    );

                timeout.CancelAfter(PeerTimeout);

                var request = await ReadMessageAsync(
                    stream,
                    timeout.Token
                );

                if (request is null)
                    return;

                var response = ProcessMessage(request);

                await WriteMessageAsync(
                    stream,
                    response,
                    timeout.Token
                );
            }
            catch (Exception exception) when (
                exception is IOException or
                JsonException or
                OperationCanceledException or
                SocketException or
                InvalidOperationException or
                ArgumentException)
            {
                Console.WriteLine(
                    $"[P2P] Receive error: {exception.Message}"
                );
            }
        }
    }

    // ============================================================
    // PROCESS MESSAGE
    // ============================================================

    private NetworkMessage ProcessMessage(
        NetworkMessage networkMessage)
    {
        switch (networkMessage.Type.ToUpperInvariant())
        {
            case "PING":
                return CreateMessage(
                    "PONG",
                    new { SentAtUtc = DateTime.UtcNow }
                );

            case "PONG":
                return CreateMessage("ACK", true);

            case "GET_CHAIN":
                return CreateMessage(
                    "CHAIN",
                    new ChainPayload
                    {
                        Difficulty = _blockChain.Difficulty,
                        Blocks = _blockChain.GetChainSnapshot()
                    }
                );

            case "CHAIN":
            {
                var payload =
                    networkMessage.Data.Deserialize<ChainPayload>();

                if (payload?.Blocks is null)
                    return CreateMessage("NACK", "Invalid chain payload.");

                bool accepted = _blockChain.TrySynchronizeChain(
                    payload.Blocks,
                    payload.Difficulty,
                    out var reason
                );

                if (!accepted)
                    return CreateMessage("NACK", reason);

                Console.WriteLine($"[SYNC] {reason}");

                StateChanged?.Invoke();

                return CreateMessage("ACK", true);
            }

            case "GET_PEERS":
                return CreateMessage("PEERS", GetPeerSnapshot());

            case "GET_MEMPOOL":
                return CreateMessage(
                    "MEMPOOL",
                    _transactionPool.Transactions.ToList()
                );

            case "MEMPOOL":
            {
                var received =
                    networkMessage.Data.Deserialize<List<Transaction>>()
                    ?? new List<Transaction>();

                var confirmedIds = _blockChain.Chain
                    .SelectMany(block => block.Transactions)
                    .Select(transaction => transaction.Id)
                    .ToHashSet(StringComparer.Ordinal);

                var combined = _transactionPool.Transactions
                    .Concat(received)
                    .Where(transaction =>
                        transaction is not null &&
                        !confirmedIds.Contains(transaction.Id))
                    .GroupBy(
                        transaction => transaction.Id,
                        StringComparer.Ordinal
                    )
                    .Select(group => group.First())
                    .ToList();

                _transactionPool.Restore(
                    combined,
                    _blockChain.GetBalances(),
                    confirmedIds
                );

                StateChanged?.Invoke();

                return CreateMessage("ACK", true);
            }

            case "BLOCK":
            {
                var block = networkMessage.Data.Deserialize<Block>();

                if (block is null)
                    return CreateMessage("NACK", "Empty block.");

                bool accepted = _blockChain.TryAddBlock(
                    block,
                    out var reason
                );

                if (!accepted)
                {
                    Console.WriteLine(
                        $"[P2P] Block {block.Index} rejected: {reason}"
                    );

                    return CreateMessage("NACK", reason);
                }

                Console.WriteLine(
                    $"[P2P] Block {block.Index} accepted."
                );

                StateChanged?.Invoke();

                return CreateMessage("ACK", true);
            }

            default:
                return CreateMessage(
                    "NACK",
                    $"Unknown message type: {networkMessage.Type}"
                );
        }
    }

    // ============================================================
    // MESSAGE CREATION
    // ============================================================

    private static NetworkMessage CreateMessage<T>(
        string type,
        T data)
    {
        return new NetworkMessage
        {
            Type = type,
            Data = JsonSerializer.SerializeToElement(data)
        };
    }

    // ============================================================
    // WRITE MESSAGE
    // ============================================================

    private static async Task WriteMessageAsync(
        NetworkStream stream,
        NetworkMessage message,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);

        if (payload.Length > 4_000_000)
            throw new IOException("Message is too large.");

        var header = new byte[sizeof(int)];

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

    // ============================================================
    // READ MESSAGE
    // ============================================================

    private static async Task<NetworkMessage?> ReadMessageAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];

        await stream.ReadExactlyAsync(
            header,
            cancellationToken
        );

        int length = BinaryPrimitives.ReadInt32BigEndian(header);

        if (length is <= 0 or > 4_000_000)
            throw new IOException("Invalid P2P message length.");

        var payload = new byte[length];

        await stream.ReadExactlyAsync(
            payload,
            cancellationToken
        );

        return JsonSerializer.Deserialize<NetworkMessage>(payload);
    }

    // ============================================================
    // DISPOSE
    // ============================================================

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        _cancellation.Cancel();

        _listener.Stop();

        try
        {
            _listenTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _cancellation.Dispose();
    }
}
