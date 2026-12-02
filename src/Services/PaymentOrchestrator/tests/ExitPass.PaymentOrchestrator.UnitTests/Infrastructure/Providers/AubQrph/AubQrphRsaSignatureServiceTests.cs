using System.Security.Cryptography;
using System.Text;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Microsoft.Extensions.Options;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphRsaSignatureServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"exitpass-aub-qrph-{Guid.NewGuid():N}");

    public AubQrphRsaSignatureServiceTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void SignAndVerify_WithRsa2048_PreservesBase64AndRejectsAlteredMessage()
    {
        using var merchant = RSA.Create(2048);
        using var platform = RSA.Create(2048);
        var service = CreateService(merchant, platform);
        var fields = new Dictionary<string, string?>
        {
            ["mch_id"] = "102560004800",
            ["nonce_str"] = "AbC123",
            ["total_fee"] = "5000"
        };

        var merchantSignature = service.Sign(fields);
        var canonicalBytes = Encoding.UTF8.GetBytes(AubQrphCanonicalizer.Canonicalize(fields));
        var independentlyEncodedSignature = Convert.ToBase64String(merchant.SignData(
            canonicalBytes,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
        Assert.Equal(independentlyEncodedSignature, merchantSignature);
        Assert.True(merchant.VerifyData(
            canonicalBytes,
            Convert.FromBase64String(merchantSignature),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));

        var platformSignature = Sign(platform, fields);
        Assert.True(service.Verify(fields, platformSignature));

        fields["total_fee"] = "5001";
        Assert.False(service.Verify(fields, platformSignature));
    }

    [Fact]
    public void Verify_WithHeaderlessSubjectPublicKeyInfo_ImportsPlatformKey()
    {
        using var merchant = RSA.Create(2048);
        using var platform = RSA.Create(2048);
        var service = CreateService(merchant, platform, headerlessPublicKey: true);
        var fields = new Dictionary<string, string?> { ["status"] = "0" };

        Assert.True(service.Verify(fields, Sign(platform, fields)));
    }

    private AubQrphRsaSignatureService CreateService(RSA merchant, RSA platform, bool headerlessPublicKey = false)
    {
        var merchantPath = Path.Combine(_directory, $"merchant-{Guid.NewGuid():N}.pem");
        var platformPath = Path.Combine(_directory, $"platform-{Guid.NewGuid():N}.txt");
        File.WriteAllText(merchantPath, merchant.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(
            platformPath,
            headerlessPublicKey
                ? Convert.ToBase64String(platform.ExportSubjectPublicKeyInfo())
                : platform.ExportSubjectPublicKeyInfoPem());

        return new AubQrphRsaSignatureService(Options.Create(new AubQrphOptions
        {
            MerchantId = "102560004800",
            MerchantProfile = "AUB_DEV",
            Environment = "TEST",
            SigningPrivateKeyPath = merchantPath,
            PlatformVerificationKeyPath = platformPath,
            NotificationUrl = "https://example.test/v1/provider/aub/qrph/notifications",
            MerchantCreateIp = "127.0.0.1"
        }));
    }

    internal static string Sign(RSA rsa, IEnumerable<KeyValuePair<string, string?>> fields) =>
        Convert.ToBase64String(rsa.SignData(
            Encoding.UTF8.GetBytes(AubQrphCanonicalizer.Canonicalize(fields)),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
