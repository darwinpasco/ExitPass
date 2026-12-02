using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphNotificationProcessorTests
{
    [Fact]
    public async Task ProcessAsync_AcknowledgesExactSuccessOnlyAfterDurableHandling()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new FakeDurableHandler(durablyHandled: true);
        var processor = CreateProcessor(fixture, handler);

        var result = await processor.ProcessAsync(ValidRequest(fixture), CancellationToken.None);

        Assert.True(result.Acknowledged);
        Assert.Equal("success", result.ResponseBody);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task ProcessAsync_WhenDurableHandlingFails_DoesNotAcknowledgeProvider()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new FakeDurableHandler(durablyHandled: false);
        var processor = CreateProcessor(fixture, handler);

        var result = await processor.ProcessAsync(ValidRequest(fixture), CancellationToken.None);

        Assert.False(result.Acknowledged);
        Assert.Null(result.ResponseBody);
        Assert.Equal(503, result.StatusCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task ProcessAsync_WhenSignatureIsInvalid_DoesNotInvokeDurableHandler()
    {
        using var fixture = new AubQrphTestFixture();
        var handler = new FakeDurableHandler(durablyHandled: true);
        var processor = CreateProcessor(fixture, handler);
        var fields = AubQrphPaymentAdapterTests.NotificationFields(fixture);
        fields["sign"] = Convert.ToBase64String(new byte[256]);

        var result = await processor.ProcessAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.Codec.Serialize(fields)),
            CancellationToken.None);

        Assert.False(result.Acknowledged);
        Assert.Equal(401, result.StatusCode);
        Assert.Equal(0, handler.CallCount);
    }

    private static AubQrphNotificationProcessor CreateProcessor(
        AubQrphTestFixture fixture,
        FakeDurableHandler handler)
    {
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(new CapturingHandler((_, _) => CapturingHandler.Xml(string.Empty))),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        return new AubQrphNotificationProcessor(
            adapter,
            handler,
            NullLogger<AubQrphNotificationProcessor>.Instance);
    }

    private static ProviderWebhookRequest ValidRequest(AubQrphTestFixture fixture) => new(
        new Dictionary<string, string>(),
        fixture.SignProviderFields(AubQrphPaymentAdapterTests.NotificationFields(fixture)));

    private sealed class FakeDurableHandler : IAubQrphVerifiedNotificationHandler
    {
        private readonly bool _durablyHandled;

        public FakeDurableHandler(bool durablyHandled) => _durablyHandled = durablyHandled;

        public int CallCount { get; private set; }

        public Task<AubQrphVerifiedNotificationHandlingResult> HandleVerifiedAsync(
            ProviderWebhookVerificationResult verification,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new AubQrphVerifiedNotificationHandlingResult(_durablyHandled, "TEST_RESULT"));
        }
    }
}
