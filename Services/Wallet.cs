using System.Security.Cryptography;
using System.Text;

namespace BlockChainP33;

public sealed class Wallet : IDisposable
{
    private readonly ECDsa _keyPair;

    public string Name { get; }

    public string PublicKey { get; }

    public string Address { get; }

    public Wallet(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Wallet name is required.");

        Name = name;
        _keyPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var publicKeyBytes = _keyPair.ExportSubjectPublicKeyInfo();

        PublicKey = Convert.ToBase64String(publicKeyBytes);
        Address = AddressFromPublicKey(publicKeyBytes);
    }

    private Wallet(string name, ECDsa keyPair)
    {
        Name = name;
        _keyPair = keyPair;

        var publicKeyBytes = _keyPair.ExportSubjectPublicKeyInfo();

        PublicKey = Convert.ToBase64String(publicKeyBytes);
        Address = AddressFromPublicKey(publicKeyBytes);
    }

    public string ExportPrivateKey()
    {
        return Convert.ToBase64String(
            _keyPair.ExportPkcs8PrivateKey()
        );
    }

    public static Wallet Import(string name, string privateKey)
    {
        var privateKeyBytes = Convert.FromBase64String(privateKey);

        var keyPair = ECDsa.Create();

        try
        {
            keyPair.ImportPkcs8PrivateKey(
                privateKeyBytes,
                out var bytesRead
            );

            if (bytesRead != privateKeyBytes.Length)
                throw new CryptographicException("Invalid private key data.");

            if (keyPair.KeySize != 256)
                throw new CryptographicException("Unsupported wallet key size.");

            return new Wallet(name, keyPair);
        }
        catch
        {
            keyPair.Dispose();
            throw;
        }
    }

    public Transaction CreateTransaction(
        string recipient,
        decimal amount,
        decimal fee)
    {
        if (string.IsNullOrWhiteSpace(recipient))
            throw new ArgumentException("Recipient address is required.");

        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount));

        if (fee < 0)
            throw new ArgumentOutOfRangeException(nameof(fee));

        var transaction = new Transaction
        {
            From = Address,
            To = recipient,
            Amount = amount,
            Fee = fee,
            PublicKey = PublicKey
        };

        transaction.Signature = Convert.ToBase64String(
            _keyPair.SignData(
                Encoding.UTF8.GetBytes(transaction.ToSigningPayload()),
                HashAlgorithmName.SHA256
            )
        );

        return transaction;
    }

    public static string AddressFromPublicKey(byte[] publicKeyBytes)
    {
        return Convert.ToHexString(
            SHA256.HashData(publicKeyBytes)
        )[..16].ToLowerInvariant();
    }

    public void Dispose()
    {
        _keyPair.Dispose();
    }
}