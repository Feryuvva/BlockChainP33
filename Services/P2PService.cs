using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BlockChainP33;

public sealed class P2PService : IDisposable
{
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(3);
    private readonly BlockChain _blockChain;
    private readonly TcpListener _listener;
    private readonly List<PeerNode> _peers = new();
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _listenTask;

    public P2PService(BlockChain blockChain, int port)
    {
        _blockChain = blockChain;
        _listener = new TcpListener(IPAddress.Any, port);
    }

    public void AddPeer(string ip, string port)
    {
        if (!int.TryParse(port, out var parsedPort) || parsedPort is < 1 or > 65535)
            throw new ArgumentException("Peer port must be between 1 and 65535.", nameof(port));

        if (_peers.All(peer => peer.Ip != ip || peer.Port != parsedPort))
            _peers.Add(new PeerNode { Ip = ip, Port = parsedPort });
    }

    public void StartListening()
    {
        _listener.Start();
        _listenTask = Task.Run(ListenAsync);
        Console.WriteLine("P2P listener started.");
    }

    public async Task SendBroadcastAsync<T>(string type, T data)
    {
        foreach (var peer in _peers)
        {
            try
            {
                using var timeout = new CancellationTokenSource(PeerTimeout);
                using var client = new TcpClient();
                await client.ConnectAsync(peer.Ip, peer.Port, timeout.Token);
                await using var stream = client.GetStream();
                await WriteMessageAsync(stream, CreateMessage(type, data), timeout.Token);
                var response = await ReadMessageAsync(stream, timeout.Token);
                peer.IsOnline = response?.Type == "ACK" && response.Data.ValueKind == JsonValueKind.True;
                if (!peer.IsOnline)
                    throw new IOException(response?.Type == "NACK" ? response.Data.ToString() : "Peer did not acknowledge the message.");

                Console.WriteLine($"Sent {type} message to {peer.Ip}:{peer.Port}.");
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or JsonException)
            {
                peer.IsOnline = false;
                Console.WriteLine($"Peer {peer.Ip}:{peer.Port} is OFFLINE: {exception.Message}");
            }
        }
    }

    public async Task CheckPeersAsync()
    {
        foreach (var peer in _peers)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var timeout = new CancellationTokenSource(PeerTimeout);
                using var client = new TcpClient();
                await client.ConnectAsync(peer.Ip, peer.Port, timeout.Token);
                await using var stream = client.GetStream();

                await WriteMessageAsync(stream, CreateMessage("PING", new { SentAtUtc = DateTime.UtcNow }), timeout.Token);
                var response = await ReadMessageAsync(stream, timeout.Token);
                stopwatch.Stop();

                if (response?.Type != "PONG")
                    throw new IOException("Peer returned no PONG response.");

                _ = ProcessMessage(response);
                peer.IsOnline = true;
                peer.LatencyMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
                Console.WriteLine($"{peer.Ip}:{peer.Port} ONLINE — {peer.LatencyMilliseconds:F2} ms");
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or JsonException)
            {
                stopwatch.Stop();
                peer.IsOnline = false;
                peer.LatencyMilliseconds = null;
                Console.WriteLine($"{peer.Ip}:{peer.Port} OFFLINE — {exception.Message}");
            }
        }
    }

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cancellation.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            try
            {
                var request = await ReadMessageAsync(stream, _cancellation.Token);
                if (request is null)
                    return;

                var response = ProcessMessage(request);
                await WriteMessageAsync(stream, response, _cancellation.Token);
            }
            catch (Exception exception) when (exception is IOException or JsonException or OperationCanceledException or SocketException)
            {
                Console.WriteLine($"P2P receive error: {exception.Message}");
            }
        }
    }

    // Універсальний обробник відповідає на PING, підтверджує PONG і приймає блоки.
    private NetworkMessage ProcessMessage(NetworkMessage networkMessage)
    {
        switch (networkMessage.Type.ToUpperInvariant())
        {
            case "PING":
                return CreateMessage("PONG", new { SentAtUtc = DateTime.UtcNow });
            case "PONG":
                return CreateMessage("ACK", true);
            case "BLOCK":
                var block = networkMessage.Data.Deserialize<Block>();
                if (block is null)
                    return CreateMessage("NACK", "Block payload is empty.");

                lock (_blockChain.Chain)
                {
                    var accepted = _blockChain.TryAddBlock(block, out var reason);
                    Console.WriteLine(accepted
                        ? $"Block {block.Index} received and accepted."
                        : $"Block {block.Index} rejected: {reason}");
                    return accepted ? CreateMessage("ACK", true) : CreateMessage("NACK", reason);
                }
            default:
                return CreateMessage("NACK", $"Unknown message type: {networkMessage.Type}");
        }
    }

    private static NetworkMessage CreateMessage<T>(string type, T data) => new()
    {
        Type = type,
        Data = JsonSerializer.SerializeToElement(data)
    };

    private static async Task WriteMessageAsync(NetworkStream stream, NetworkMessage message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<NetworkMessage?> ReadMessageAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > 4_000_000)
            throw new IOException("Invalid P2P message length.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonSerializer.Deserialize<NetworkMessage>(payload);
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _listener.Stop();
        try { _listenTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
        _cancellation.Dispose();
    }
}
