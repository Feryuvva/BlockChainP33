using System.Security.Cryptography;
using System.Text;

namespace BlockChainP33;

public sealed class Wallet : IDisposable
{
    private readonly ECDsa _keyPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string Name { get; }
    public string PublicKey { get; }
    public string Address { get; }

    public Wallet(string name)
    {
        Name = name;
        var publicKeyBytes = _keyPair.ExportSubjectPublicKeyInfo();
        PublicKey = Convert.ToBase64String(publicKeyBytes);
        Address = AddressFromPublicKey(publicKeyBytes);
    }

    public Transaction CreateTransaction(string recipient, decimal amount, decimal fee)
    {
        var transaction = new Transaction
        {
            From = Address,
            To = recipient,
            Amount = amount,
            Fee = fee,
            PublicKey = PublicKey
        };
        transaction.Signature = Convert.ToBase64String(
            _keyPair.SignData(Encoding.UTF8.GetBytes(transaction.ToSigningPayload()), HashAlgorithmName.SHA256));
        return transaction;
    }

    public static string AddressFromPublicKey(byte[] publicKeyBytes)
    {
        return Convert.ToHexString(SHA256.HashData(publicKeyBytes))[..16].ToLowerInvariant();
    }

    public void Dispose() => _keyPair.Dispose();
}
