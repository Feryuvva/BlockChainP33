
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BlockChainP33;

public sealed class P2PService : IDisposable
{
    private static readonly TimeSpan PeerTimeout =
        TimeSpan.FromSeconds(3);

    private readonly BlockChain _blockChain;
    private readonly TcpListener _listener;
    private readonly List<PeerNode> _peers = new();

    private readonly object _peerLock = new();

    private readonly CancellationTokenSource _cancellation = new();

    private Task? _listenTask;
    private bool _disposed;

    // Event fired when the node state changes.
    public event Action? StateChanged;

    public P2PService(BlockChain blockChain, int port)
    {
        ArgumentNullException.ThrowIfNull(blockChain);

        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        _blockChain = blockChain;
        _listener = new TcpListener(IPAddress.Any, port);
    }

    // ============================================================
    // PEER MANAGEMENT
    // ============================================================

    public void AddPeer(string ip, string port)
    {
        if (!IPAddress.TryParse(ip, out var parsedIp))
            throw new ArgumentException("Invalid peer IP address.", nameof(ip));

        if (!int.TryParse(port, out var parsedPort) ||
            parsedPort is < 1 or > 65535)
        {
            throw new ArgumentException(
                "Peer port must be between 1 and 65535.",
                nameof(port)
            );
        }

        var normalizedIp = parsedIp.ToString();

        bool added = false;

        lock (_peerLock)
        {
            if (_peers.All(peer =>
                    !string.Equals(
                        peer.Ip,
                        normalizedIp,
                        StringComparison.OrdinalIgnoreCase
                    ) ||
                    peer.Port != parsedPort))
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
        foreach (var peer in peers)
        {
            if (peer is null)
                continue;

            try
            {
                AddPeer(
                    peer.Ip,
                    peer.Port.ToString()
                );
            }
            catch (ArgumentException exception)
            {
                Console.WriteLine(
                    $"[P2P] Invalid saved peer: {exception.Message}"
                );
            }
        }
    }

    private bool UpdatePeerStatus(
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
                )
            );

            if (peer is null)
                return false;

            changed = peer.IsOnline != isOnline;

            peer.IsOnline = isOnline;
            peer.LatencyMilliseconds = latency;
        }

        if (changed)
            StateChanged?.Invoke();

        return true;
    }

    // ============================================================
    // START LISTENER
    // ============================================================

    public void StartListening()
    {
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
                using var timeout =
                    new CancellationTokenSource(PeerTimeout);

                using var client = new TcpClient();

                await client.ConnectAsync(
                    peer.Ip,
                    peer.Port,
                    timeout.Token
                );

                await using var stream = client.GetStream();

                var message = CreateMessage(type, data);

                await WriteMessageAsync(
                    stream,
                    message,
                    timeout.Token
                );

                var response = await ReadMessageAsync(
                    stream,
                    timeout.Token
                );

                if (response?.Type != "ACK" ||
                    response.Data.ValueKind != JsonValueKind.True)
                {
                    UpdatePeerStatus(
                        peer.Ip,
                        peer.Port,
                        false,
                        null
                    );

                    Console.WriteLine(
                        $"[P2P] {peer.Ip}:{peer.Port} rejected {type}."
                    );

                    continue;
                }

                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    true,
                    null
                );

                Console.WriteLine(
                    $"[P2P] Sent {type} to {peer.Ip}:{peer.Port}."
                );
            }
            catch (Exception exception) when (
                exception is IOException or
                SocketException or
                OperationCanceledException or
                JsonException)
            {
                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    false,
                    null
                );

                Console.WriteLine(
                    $"[P2P] Peer {peer.Ip}:{peer.Port} OFFLINE: {exception.Message}"
                );
            }
        }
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
                using var timeout =
                    new CancellationTokenSource(PeerTimeout);

                using var client = new TcpClient();

                await client.ConnectAsync(
                    peer.Ip,
                    peer.Port,
                    timeout.Token
                );

                await using var stream = client.GetStream();

                await WriteMessageAsync(
                    stream,
                    CreateMessage(
                        "PING",
                        new { SentAtUtc = DateTime.UtcNow }
                    ),
                    timeout.Token
                );

                var response = await ReadMessageAsync(
                    stream,
                    timeout.Token
                );

                stopwatch.Stop();

                if (response?.Type != "PONG")
                    throw new IOException("Peer returned no PONG response.");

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
            }
            catch (Exception exception) when (
                exception is IOException or
                SocketException or
                OperationCanceledException or
                JsonException)
            {
                stopwatch.Stop();

                UpdatePeerStatus(
                    peer.Ip,
                    peer.Port,
                    false,
                    null
                );

                Console.WriteLine(
                    $"{peer.Ip}:{peer.Port} OFFLINE — {exception.Message}"
                );
            }
        }
    }

    // ============================================================
    // LISTEN FOR CONNECTIONS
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

            _ = Task.Run(
                () => HandleClientAsync(client)
            );
        }
    }

    // ============================================================
    // HANDLE INCOMING CLIENT
    // ============================================================

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            try
            {
                var request = await ReadMessageAsync(
                    stream,
                    _cancellation.Token
                );

                if (request is null)
                    return;

                var response = ProcessMessage(request);

                await WriteMessageAsync(
                    stream,
                    response,
                    _cancellation.Token
                );
            }
            catch (Exception exception) when (
                exception is IOException or
                JsonException or
                OperationCanceledException or
                SocketException or
                InvalidOperationException)
            {
                Console.WriteLine(
                    $"[P2P] Receive error: {exception.Message}"
                );
            }
        }
    }

    // ============================================================
    // PROCESS NETWORK MESSAGE
    // ============================================================

    private NetworkMessage ProcessMessage(
        NetworkMessage networkMessage)
    {
        switch (networkMessage.Type.ToUpperInvariant())
        {
            // ----------------------------------------------------
            // PING
            // ----------------------------------------------------

            case "PING":
            {
                return CreateMessage(
                    "PONG",
                    new
                    {
                        SentAtUtc = DateTime.UtcNow
                    }
                );
            }

            // ----------------------------------------------------
            // PONG
            // ----------------------------------------------------

            case "PONG":
            {
                return CreateMessage("ACK", true);
            }

            // ----------------------------------------------------
            // BLOCK
            // ----------------------------------------------------

            case "BLOCK":
            {
                var block = networkMessage.Data.Deserialize<Block>();

                if (block is null)
                {
                    return CreateMessage(
                        "NACK",
                        "Block payload is empty."
                    );
                }

                // TryAddBlock performs its own chain locking
                // and validates the received block.

                var accepted = _blockChain.TryAddBlock(
                    block,
                    out var reason
                );

                if (!accepted)
                {
                    Console.WriteLine(
                        $"[P2P] Block {block.Index} rejected: {reason}"
                    );

                    return CreateMessage(
                        "NACK",
                        reason
                    );
                }

                Console.WriteLine(
                    $"[P2P] Block {block.Index} received and accepted."
                );

                // Save the changes received from another node.
                StateChanged?.Invoke();

                return CreateMessage("ACK", true);
            }

            // ----------------------------------------------------
            // UNKNOWN MESSAGE
            // ----------------------------------------------------

            default:
            {
                return CreateMessage(
                    "NACK",
                    $"Unknown message type: {networkMessage.Type}"
                );
            }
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

        var length = BinaryPrimitives.ReadInt32BigEndian(header);

        if (length is <= 0 or > 4_000_000)
        {
            throw new IOException(
                "Invalid P2P message length."
            );
        }

        var payload = new byte[length];

        await stream.ReadExactlyAsync(
            payload,
            cancellationToken
        );

        return JsonSerializer.Deserialize<NetworkMessage>(
            payload
        );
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
            _listenTask?.Wait(
                TimeSpan.FromSeconds(1)
            );
        }
        catch (AggregateException)
        {
            // Listener task has already stopped.
        }

        _cancellation.Dispose();
    }
}
