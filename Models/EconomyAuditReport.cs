namespace BlockChainP33;

public sealed class EconomyAuditReport
{
    public IReadOnlyDictionary<string, decimal> WalletBalances { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

    public decimal TotalWalletBalances { get; init; }
    public decimal TotalFeesPaid { get; init; }
    public decimal TotalCoinsCreatedByMining { get; init; }
    public bool IsBalanced { get; init; }
}
