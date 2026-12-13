using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BlockChainP33;

public class Transaction
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public decimal Fee { get; set; }
    public DateTime TimeStamp { get; set; } = DateTime.UtcNow;
    public bool IsCoinbase { get; set; }
    public string PublicKey { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;

    public string ToSigningPayload() => string.Join('|',
        Id, From, To,
        Amount.ToString(CultureInfo.InvariantCulture),
        Fee.ToString(CultureInfo.InvariantCulture),
        TimeStamp.Ticks.ToString(CultureInfo.InvariantCulture),
        PublicKey);

    public string ToCanonicalString() => $"{ToSigningPayload()}|{Signature}|{(IsCoinbase ? "1" : "0")}";

    public bool HasValidSignature()
    {
        if (IsCoinbase || string.IsNullOrWhiteSpace(PublicKey) || string.IsNullOrWhiteSpace(Signature))
            return false;

        try
        {
            var publicKeyBytes = Convert.FromBase64String(PublicKey);
            if (!string.Equals(From, Wallet.AddressFromPublicKey(publicKeyBytes), StringComparison.Ordinal))
                return false;

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKeyBytes, out var bytesRead);
            return bytesRead == publicKeyBytes.Length &&
                   ecdsa.VerifyData(Encoding.UTF8.GetBytes(ToSigningPayload()), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
