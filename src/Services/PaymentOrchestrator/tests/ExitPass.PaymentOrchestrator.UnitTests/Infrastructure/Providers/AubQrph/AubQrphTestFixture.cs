using System.Net;
using System.Security.Cryptography;
using System.Text;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Microsoft.Extensions.Options;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

internal sealed class AubQrphTestFixture : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"exitpass-aub-fixture-{Guid.NewGuid():N}");

    public AubQrphTestFixture()
    {
        Directory.CreateDirectory(_directory);
        MerchantKey = RSA.Create(2048);
        PlatformKey = RSA.Create(2048);
        var merchantPath = Path.Combine(_directory, "merchant.pk8.pem");
        var platformPath = Path.Combine(_directory, "platform.txt");
        File.WriteAllText(merchantPath, MerchantKey.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(platformPath, Convert.ToBase64String(PlatformKey.ExportSubjectPublicKeyInfo()));
        Options = new AubQrphOptions
        {
            GatewayUrl = "https://aub.test/pay/gateway",
            MerchantId = "102560004800",
            MerchantProfile = "AUB_DEV",
            Environment = "TEST",
            SigningPrivateKeyPath = merchantPath,
            PlatformVerificationKeyPath = platformPath,
            NotificationUrl = "https://webpay.test/v1/provider/aub/qrph/notifications",
            MerchantCreateIp = "127.0.0.1",
            ProviderProductCode = "AUB_QRPH_DEV",
            TimeoutSeconds = 5,
            QrExpiryMinutes = 15
        };
        Codec = new AubQrphXmlCodec();
        SignatureService = new AubQrphRsaSignatureService(Microsoft.Extensions.Options.Options.Create(Options));
    }

    public RSA MerchantKey { get; }

    public RSA PlatformKey { get; }

    public AubQrphOptions Options { get; }

    public AubQrphXmlCodec Codec { get; }

    public AubQrphRsaSignatureService SignatureService { get; }

    public string SignProviderFields(IDictionary<string, string?> fields)
    {
        var signature = Convert.ToBase64String(PlatformKey.SignData(
            Encoding.UTF8.GetBytes(AubQrphCanonicalizer.Canonicalize(fields)),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
        fields["sign"] = signature;
        return Codec.Serialize(fields);
    }

    public AubQrphClient CreateClient(HttpMessageHandler handler) => new(
        new HttpClient(handler),
        Microsoft.Extensions.Options.Options.Create(Options),
        SignatureService,
        Codec);

    public void Dispose()
    {
        MerchantKey.Dispose();
        PlatformKey.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}

internal sealed class CapturingHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responseFactory;

    public CapturingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responseFactory) =>
        _responseFactory = responseFactory;

    public string? LastRequestBody { get; private set; }

    public Uri? LastRequestUri { get; private set; }

    public int CallCount { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        CallCount++;
        LastRequestUri = request.RequestUri;
        LastRequestBody = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);
        return _responseFactory(request, LastRequestBody);
    }

    public static HttpResponseMessage Xml(string xml, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml")
        };
}
