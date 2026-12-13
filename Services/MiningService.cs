using System.Diagnostics;

namespace BlockChainP33;

public class MiningService
{
    private readonly HashingService _hashingService = new();

    public int WorkerCount { get; }

    public MiningService(int? workerCount = null)
    {
        WorkerCount = Math.Max(1, workerCount ?? Environment.ProcessorCount);
    }

    public void MineBlock(Block block, int difficulty)
    {
        if (difficulty is < 0 or > 64)
            throw new ArgumentOutOfRangeException(nameof(difficulty), "Difficulty must be between 0 and 64.");

        var targetPrefix = new string('0', difficulty);
        var stopwatch = Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource();
        long foundNonce = -1;
        string? foundHash = null;

        Parallel.For(0, WorkerCount, (worker, state) =>
        {
            long nonce = worker;
            while (!cancellation.IsCancellationRequested)
            {
                var hash = _hashingService.ComputeBlockHash(block, nonce);
                if (hash.StartsWith(targetPrefix, StringComparison.Ordinal))
                {
                    if (Interlocked.CompareExchange(ref foundNonce, nonce, -1) == -1)
                    {
                        foundHash = hash;
                        cancellation.Cancel();
                    }
                    break;
                }

                nonce += WorkerCount;
            }
        });

        stopwatch.Stop();
        if (foundNonce < 0 || foundHash is null)
            throw new InvalidOperationException("Mining was stopped before a valid nonce was found.");

        block.Nonce = foundNonce;
        block.Hash = foundHash;
        block.MiningDuration = stopwatch.Elapsed;
    }
}
