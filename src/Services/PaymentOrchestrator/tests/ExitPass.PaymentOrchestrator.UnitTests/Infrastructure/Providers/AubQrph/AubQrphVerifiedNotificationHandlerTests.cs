using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.Observability;
using ExitPass.PaymentOrchestrator.Application.UseCases.VerifyProviderWebhook;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphVerifiedNotificationHandlerTests
{
    private static readonly Guid PaymentAttemptId = Guid.Parse("0f72002a-78c0-4d7e-b7c1-926c44665f3a");
    private static readonly Guid ParkingSessionId = Guid.Parse("58931a43-eef2-43fa-887a-38a9874d72e7");
    private static readonly Guid CorrelationId = Guid.Parse("6de95bb4-8f5a-4170-9184-e8eb4cb15c57");

    [Fact]
    public async Task ProcessAsync_WithLegacyPersistedProductBinding_AcknowledgesOnlyAfterDurableFinalityReport()
    {
        using var fixture = new AubQrphTestFixture();
        var dependencies = CreateDependencies(
            fixture,
            PersistedSession() with { ProviderProduct = "AUB_QRPH_DEV" });
        var processor = CreateProcessor(fixture, dependencies);

        var result = await processor.ProcessAsync(ValidRequest(fixture), CancellationToken.None);

        Assert.True(result.Acknowledged, result.Code);
        Assert.Equal("success", result.ResponseBody);
        dependencies.Reporter.Verify(reporter => reporter.ReportVerifiedOutcomeAsync(
            It.Is<VerifiedPaymentOutcomeReport>(report =>
                report.PaymentAttemptId == PaymentAttemptId &&
                report.ParkingSessionId == ParkingSessionId &&
                report.AmountMinor == 5000 &&
                report.Currency == "PHP" &&
                report.ProviderCode == "AUB"),
            It.IsAny<CancellationToken>()), Times.Once);
        dependencies.WebhookEvents.Verify(repository => repository.AddAsync(
            It.Is<ProviderWebhookEventRecord>(record => record.ProviderCode == "AUB"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_WhenOptionalAttachIsAbsent_ResolvesAttemptFromSignedMerchantOrder()
    {
        using var fixture = new AubQrphTestFixture();
        var dependencies = CreateDependencies(fixture, PersistedSession());
        var processor = CreateProcessor(fixture, dependencies);
        var fields = AubQrphPaymentAdapterTests.NotificationFields(fixture);
        fields.Remove("attach");

        var result = await processor.ProcessAsync(
            new ProviderWebhookRequest(
                new Dictionary<string, string>(),
                fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.True(result.Acknowledged, result.Code);
        dependencies.Reporter.Verify(reporter => reporter.ReportVerifiedOutcomeAsync(
            It.Is<VerifiedPaymentOutcomeReport>(report => report.PaymentAttemptId == PaymentAttemptId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_SignedFailureThenLateSuccess_AcknowledgesBothAndReportsOnlySuccess()
    {
        using var fixture = new AubQrphTestFixture();
        var dependencies = CreateDependencies(fixture, PersistedSession());
        var processor = CreateProcessor(fixture, dependencies);
        var failureFields = AubQrphPaymentAdapterTests.NotificationFields(fixture);
        failureFields["pay_result"] = "1";
        var successFields = AubQrphPaymentAdapterTests.NotificationFields(fixture);
        successFields["pay_result"] = "0";
        successFields["time_end"] = "20261202204630";

        var failure = await processor.ProcessAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(failureFields)),
            CancellationToken.None);
        var success = await processor.ProcessAsync(
            new ProviderWebhookRequest(new Dictionary<string, string>(), fixture.SignProviderFields(successFields)),
            CancellationToken.None);

        Assert.True(failure.Acknowledged, failure.Code);
        Assert.True(success.Acknowledged, success.Code);
        dependencies.ProviderSessions.Verify(repository => repository.MarkWebhookOutcomeAsync(
            "AUB", "1234567890123456", "AUB-TXN-1", "PENDINGPROVIDER", It.IsAny<CancellationToken>()), Times.Once);
        dependencies.ProviderSessions.Verify(repository => repository.MarkWebhookOutcomeAsync(
            "AUB", "1234567890123456", "AUB-TXN-1", "SUCCEEDED", It.IsAny<CancellationToken>()), Times.Once);
        dependencies.Reporter.Verify(reporter => reporter.ReportVerifiedOutcomeAsync(
            It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()), Times.Once);
        dependencies.WebhookEvents.Verify(repository => repository.AddAsync(
            It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ProcessAsync_WhenOptionalAttachIsPresentButMismatched_RejectsPersistedBinding()
    {
        using var fixture = new AubQrphTestFixture();
        var dependencies = CreateDependencies(fixture, PersistedSession());
        var processor = CreateProcessor(fixture, dependencies);
        var fields = AubQrphPaymentAdapterTests.NotificationFields(fixture);
        fields["attach"] = Guid.NewGuid().ToString("D");

        var result = await processor.ProcessAsync(
            new ProviderWebhookRequest(
                new Dictionary<string, string>(),
                fixture.SignProviderFields(fields)),
            CancellationToken.None);

        Assert.False(result.Acknowledged);
        Assert.Equal("AUB_QRPH_NOTIFICATION_ATTEMPT_MISMATCH", result.Code);
        dependencies.Reporter.Verify(reporter => reporter.ReportVerifiedOutcomeAsync(
            It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_WhenPersistedMerchantIdDiffers_RejectsBeforeEvidencePersistence()
    {
        using var fixture = new AubQrphTestFixture();
        var persisted = PersistedSession() with
        {
            RequestPayloadJson = "{\"Metadata\":{\"merchant_id\":\"OTHER-MERCHANT\"}}"
        };
        var dependencies = CreateDependencies(fixture, persisted);
        var processor = CreateProcessor(fixture, dependencies);

        var result = await processor.ProcessAsync(ValidRequest(fixture), CancellationToken.None);

        Assert.False(result.Acknowledged);
        Assert.Equal("AUB_QRPH_NOTIFICATION_MERCHANT_MISMATCH", result.Code);
        dependencies.WebhookEvents.Verify(repository => repository.AddAsync(
            It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("OTHER_ORDER", "AUB_DEV", "TEST", 5000, "PHP", "AUB_QRPH_NOTIFICATION_ORDER_MISMATCH")]
    [InlineData("EP_ORDER_0001", "OTHER", "TEST", 5000, "PHP", "AUB_QRPH_NOTIFICATION_PROFILE_MISMATCH")]
    [InlineData("EP_ORDER_0001", "AUB_DEV", "OTHER", 5000, "PHP", "AUB_QRPH_NOTIFICATION_ENVIRONMENT_MISMATCH")]
    [InlineData("EP_ORDER_0001", "AUB_DEV", "TEST", 5001, "PHP", "AUB_QRPH_NOTIFICATION_AMOUNT_MISMATCH")]
    [InlineData("EP_ORDER_0001", "AUB_DEV", "TEST", 5000, "USD", "AUB_QRPH_NOTIFICATION_CURRENCY_MISMATCH")]
    public async Task ProcessAsync_WithPersistedBindingMismatch_DoesNotPersistOrAcknowledge(
        string order,
        string profile,
        string environment,
        long amount,
        string currency,
        string expectedCode)
    {
        using var fixture = new AubQrphTestFixture();
        var persisted = PersistedSession() with
        {
            MerchantOrderReference = order,
            MerchantProfileCode = profile,
            ProviderEnvironment = environment,
            AmountMinorUnits = amount,
            CurrencyCode = currency
        };
        var dependencies = CreateDependencies(fixture, persisted);
        var processor = CreateProcessor(fixture, dependencies);

        var result = await processor.ProcessAsync(ValidRequest(fixture), CancellationToken.None);

        Assert.False(result.Acknowledged);
        Assert.Equal(503, result.StatusCode);
        dependencies.WebhookEvents.Verify(repository => repository.AddAsync(
            It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()), Times.Never);
        dependencies.Reporter.Verify(reporter => reporter.ReportVerifiedOutcomeAsync(
            It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(expectedCode, result.Code);
    }

    private static AubQrphNotificationProcessor CreateProcessor(
        AubQrphTestFixture fixture,
        Dependencies dependencies)
    {
        var adapter = new AubQrphPaymentAdapter(
            fixture.CreateClient(new CapturingHandler((_, _) => CapturingHandler.Xml(string.Empty))),
            Options.Create(fixture.Options),
            fixture.Codec,
            fixture.SignatureService);
        var handler = new AubQrphVerifiedNotificationHandler(
            NullLogger<VerifyProviderWebhookHandler>.Instance,
            adapter,
            dependencies.WebhookEvents.Object,
            dependencies.ProviderSessions.Object,
            dependencies.Reporter.Object,
            new PaymentOrchestratorMetrics());
        return new AubQrphNotificationProcessor(
            adapter,
            handler,
            NullLogger<AubQrphNotificationProcessor>.Instance);
    }

    private static Dependencies CreateDependencies(
        AubQrphTestFixture fixture,
        ProviderSessionRecord persisted)
    {
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        providerSessions.Setup(repository => repository.FindByMerchantOrderReferenceAsync(
                "AUB", "EP_ORDER_0001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(persisted);
        providerSessions.Setup(repository => repository.FindByProviderSessionIdAsync(
                "AUB", "1234567890123456", It.IsAny<CancellationToken>()))
            .ReturnsAsync(persisted);
        providerSessions.Setup(repository => repository.MarkWebhookOutcomeAsync(
                "AUB", "1234567890123456", "AUB-TXN-1", "SUCCEEDED", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        providerSessions.Setup(repository => repository.MarkWebhookOutcomeAsync(
                "AUB", "1234567890123456", "AUB-TXN-1", "PENDINGPROVIDER", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var webhookEvents = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        webhookEvents.Setup(repository => repository.ExistsByProviderEventIdAsync(
                "AUB", It.Is<string>(value => value.Length == 64), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        webhookEvents.Setup(repository => repository.AddAsync(
                It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);
        reporter.Setup(value => value.ReportVerifiedOutcomeAsync(
                It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return new Dependencies(providerSessions, webhookEvents, reporter);
    }

    private static ProviderSessionRecord PersistedSession() => new(
        Guid.Parse("10000000-0000-0000-0000-000000000010"),
        PaymentAttemptId,
        "AUB",
        "AUB_QRPH",
        "1234567890123456",
        null,
        "PENDING",
        null,
        "000201010212qr-payload",
        DateTimeOffset.Parse("2026-12-02T13:00:00Z"),
        "aub-test",
        CorrelationId,
        "{\"Metadata\":{\"merchant_id\":\"102560004800\"}}",
        "{}",
        DateTimeOffset.Parse("2026-12-02T12:00:00Z"),
        5000,
        "PHP",
        "AUB_DEV",
        "TEST",
        "EP_ORDER_0001",
        Guid.Parse("30000000-0000-0000-0000-000000000030"),
        "PAYMONGO",
        "DISPATCH_CONFIRMED",
        null,
        ParkingSessionId);

    private static ProviderWebhookRequest ValidRequest(AubQrphTestFixture fixture) => new(
        new Dictionary<string, string>(),
        fixture.SignProviderFields(AubQrphPaymentAdapterTests.NotificationFields(fixture)));

    private sealed record Dependencies(
        Mock<IProviderSessionRepository> ProviderSessions,
        Mock<IProviderWebhookEventRepository> WebhookEvents,
        Mock<ICentralPmsPaymentOutcomeReporter> Reporter);
}
