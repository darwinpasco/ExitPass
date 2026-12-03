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
        MerchantKeyPath = Path.Combine(_directory, "merchant.pk8.pem");
        PlatformKeyPath = Path.Combine(_directory, "platform.txt");
        File.WriteAllText(MerchantKeyPath, MerchantKey.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(PlatformKeyPath, Convert.ToBase64String(PlatformKey.ExportSubjectPublicKeyInfo()));
        Options = new AubQrphOptions
        {
            Enabled = true,
            GatewayUrl = "https://aub.test/pay/gateway",
            MerchantId = "102560004800",
            MerchantProfile = "AUB_DEV",
            Environment = "TEST",
            SigningPrivateKeyPath = MerchantKeyPath,
            SigningPublicKeySpkiSha256 = Convert.ToHexString(SHA256.HashData(MerchantKey.ExportSubjectPublicKeyInfo())),
            PlatformVerificationKeyPath = PlatformKeyPath,
            PlatformVerificationKeySpkiSha256 = Convert.ToHexString(SHA256.HashData(PlatformKey.ExportSubjectPublicKeyInfo())),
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

    public string MerchantKeyPath { get; }

    public string PlatformKeyPath { get; }

    public AubQrphOptions Options { get; }

    public AubQrphXmlCodec Codec { get; }

    public AubQrphRsaSignatureService SignatureService { get; }

    public string SignProviderFields(
        IDictionary<string, string?> fields,
        bool includeProtocolIdentity = true)
    {
        if (includeProtocolIdentity)
        {
            if (!fields.ContainsKey("version")) fields["version"] = "2.0";
            if (!fields.ContainsKey("charset")) fields["charset"] = "UTF-8";
            if (!fields.ContainsKey("sign_type")) fields["sign_type"] = AubQrphClient.SignType;
            if (!fields.ContainsKey("nonce_str")) fields["nonce_str"] = "ProviderNonce001";
        }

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
