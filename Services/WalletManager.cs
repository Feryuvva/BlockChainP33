namespace BlockChainP33;

public sealed class WalletManager : IDisposable
{
    private readonly List<Wallet> _wallets = new();

    public IReadOnlyList<Wallet> Wallets => _wallets;

    public Wallet? ActiveWallet { get; private set; }

    public int Count => _wallets.Count;

    public Wallet CreateWallet(string name)
    {
        if (_wallets.Any(wallet =>
            wallet.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Wallet name already exists.");
        }

        var wallet = new Wallet(name);

        _wallets.Add(wallet);

        if (ActiveWallet is null)
            ActiveWallet = wallet;

        return wallet;
    }

    public bool TrySetActiveWallet(string nameOrAddress)
    {
        var wallet = _wallets.FirstOrDefault(item =>
            item.Name.Equals(nameOrAddress, StringComparison.OrdinalIgnoreCase) ||
            item.Address.Equals(nameOrAddress, StringComparison.OrdinalIgnoreCase)
        );

        if (wallet is null)
            return false;

        ActiveWallet = wallet;
        return true;
    }

    public Wallet? FindByAddress(string address)
    {
        return _wallets.FirstOrDefault(wallet =>
            wallet.Address.Equals(address, StringComparison.OrdinalIgnoreCase)
        );
    }

    public List<StoredWallet> Export()
    {
        return _wallets.Select(wallet => new StoredWallet
        {
            Name = wallet.Name,
            PrivateKey = wallet.ExportPrivateKey()
        }).ToList();
    }

    public bool TryRestore(
        IEnumerable<StoredWallet> records,
        string? activeWalletAddress,
        out string error)
    {
        error = string.Empty;

        var restored = new List<Wallet>();

        try
        {
            foreach (var record in records)
            {
                if (string.IsNullOrWhiteSpace(record.Name) ||
                    string.IsNullOrWhiteSpace(record.PrivateKey))
                {
                    throw new InvalidDataException("Invalid wallet record.");
                }

                if (restored.Any(wallet =>
                    wallet.Name.Equals(record.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException("Duplicate wallet name.");
                }

                var wallet = Wallet.Import(
                    record.Name,
                    record.PrivateKey
                );

                if (restored.Any(existing =>
                    existing.Address == wallet.Address))
                {
                    wallet.Dispose();
                    throw new InvalidDataException("Duplicate wallet address.");
                }

                restored.Add(wallet);
            }

            Wallet? active = null;

            if (!string.IsNullOrWhiteSpace(activeWalletAddress))
            {
                active = restored.FirstOrDefault(wallet =>
                    wallet.Address.Equals(
                        activeWalletAddress,
                        StringComparison.OrdinalIgnoreCase
                    )
                );

                if (active is null)
                    throw new InvalidDataException("Active wallet does not exist.");
            }
            else if (restored.Count > 0)
            {
                throw new InvalidDataException("Active wallet is not specified.");
            }

            // Заменяем рабочие кошельки только после успешной проверки всех данных.
            foreach (var wallet in _wallets)
                wallet.Dispose();

            _wallets.Clear();
            _wallets.AddRange(restored);
            ActiveWallet = active;

            return true;
        }
        catch (Exception exception)
        {
            foreach (var wallet in restored)
                wallet.Dispose();

            error = exception.Message;
            return false;
        }
    }

    public void Dispose()
    {
        foreach (var wallet in _wallets)
            wallet.Dispose();

        _wallets.Clear();
        ActiveWallet = null;
    }
}