using ExitPass.PaymentOrchestrator.Application.Abstractions.Integrations;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Application.UseCases.VerifyProviderWebhook;
using ExitPass.PaymentOrchestrator.Contracts.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Application.UseCases.VerifyProviderWebhook;

/// <summary>
/// Unit tests for <see cref="VerifyProviderWebhookHandler" />.
///
/// BRD:
/// - 9.10 Payment Processing and Confirmation
/// - 9.13 Timeout, Retry, and Duplicate Handling
/// - 14 Audit, Logging, and Reporting
///
/// SDD:
/// - 10.5.2 Payment Provider Webhook
/// - 10.5.3 Report Verified Payment Outcome
/// - 10.7 Idempotency and Concurrency Rules
///
/// Invariants Enforced:
/// - Only verified provider outcomes may enter the platform.
/// - Duplicate provider callbacks must not create duplicate control transitions.
/// - Only Central PMS may finalize PaymentAttempt state.
/// - Non-authoritative provider events for a rail must not mutate business state.
/// </summary>
public sealed class VerifyProviderWebhookHandlerTests
{
    [Fact]
    public async Task HandleAsync_WhenWebhookIsNotAuthentic_ReturnsRejected()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateNotAuthenticVerificationResult());

        var handler = CreateHandler(adapter, repository, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.False(result.Duplicate);
        Assert.False(result.Ignored);
        Assert.Equal("WEBHOOK_NOT_AUTHENTIC", result.Code);

        repository.Verify(
            x => x.ExistsByProviderEventIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenEventIsNonAuthoritativeForCheckoutRail_ReturnsAcceptedIgnored()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticPaymentPaidVerificationResult());

        var handler = CreateHandler(adapter, repository, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.False(result.Duplicate);
        Assert.True(result.Ignored);
        Assert.Equal("evt_test_009", result.Code);

        repository.Verify(
            x => x.ExistsByProviderEventIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenDuplicateTerminalEventExistsBeforePersistence_ReplaysOutcomeThenReturnsAcceptedDuplicate()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        repository
            .Setup(x => x.ExistsByProviderEventIdAsync("PAYMONGO", "evt_test_009", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        reporter
            .Setup(x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(adapter, repository, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.True(result.Duplicate);
        Assert.False(result.Ignored);
        Assert.Equal("evt_test_009", result.Code);

        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(
                It.Is<VerifiedPaymentOutcomeReport>(r =>
                    r.EventId == "evt_test_009" &&
                    r.IsTerminal &&
                    r.IsSuccess),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenDuplicateTerminalOutcomeReplayFails_PropagatesFailure()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        repository
            .Setup(x => x.ExistsByProviderEventIdAsync("PAYMONGO", "evt_test_009", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        reporter
            .Setup(x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("central unavailable"));

        var handler = CreateHandler(adapter, repository, reporter);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            handler.HandleAsync(CreateRequest(), CancellationToken.None));

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenDuplicateTerminalEventDetectedDuringPersistence_ReplaysOutcomeThenReturnsAcceptedDuplicate()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        repository
            .Setup(x => x.ExistsByProviderEventIdAsync("PAYMONGO", "evt_test_009", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        repository
            .Setup(x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DuplicateProviderWebhookEventException("duplicate"));

        reporter
            .Setup(x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(adapter, repository, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.True(result.Duplicate);
        Assert.False(result.Ignored);
        Assert.Equal("evt_test_009", result.Code);

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(
                It.Is<VerifiedPaymentOutcomeReport>(r =>
                    r.EventId == "evt_test_009" &&
                    r.IsTerminal &&
                    r.IsSuccess),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenTransactionalCommitFindsIdenticalDuplicate_ReplaysOutcomeWithoutLegacyWrites()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var committer = repository.As<IProviderWebhookOutcomeCommitter>();
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());
        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync("PAYMONGO", "cs_293285f3347f5496c48332d8", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateProviderSessionRecord("PAYMONGO", "cs_293285f3347f5496c48332d8"));
        committer
            .Setup(x => x.CommitVerifiedOutcomeAsync(
                It.IsAny<ProviderWebhookEventRecord>(),
                "SUCCEEDED",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderWebhookOutcomeCommitResult.IdenticalDuplicate);
        reporter
            .Setup(x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(adapter, repository, providerSessions, reporter);
        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.True(result.Duplicate);
        Assert.Equal("evt_test_009", result.Code);
        repository.Verify(
            x => x.ExistsByProviderEventIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);
        providerSessions.Verify(
            x => x.MarkWebhookOutcomeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenTransactionalCommitFindsAlteredDuplicate_RejectsEvidence()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var committer = repository.As<IProviderWebhookOutcomeCommitter>();
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());
        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync("PAYMONGO", "cs_293285f3347f5496c48332d8", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateProviderSessionRecord("PAYMONGO", "cs_293285f3347f5496c48332d8"));
        committer
            .Setup(x => x.CommitVerifiedOutcomeAsync(
                It.IsAny<ProviderWebhookEventRecord>(),
                "SUCCEEDED",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProviderWebhookEvidenceConflictException("evt_test_009"));

        var handler = CreateHandler(adapter, repository, providerSessions, reporter);
        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal("WEBHOOK_DUPLICATE_EVIDENCE_MISMATCH", result.Code);
        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenTransactionalCommitFindsTerminalConflict_RejectsOutcome()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var committer = repository.As<IProviderWebhookOutcomeCommitter>();
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());
        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync("PAYMONGO", "cs_293285f3347f5496c48332d8", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateProviderSessionRecord("PAYMONGO", "cs_293285f3347f5496c48332d8"));
        committer
            .Setup(x => x.CommitVerifiedOutcomeAsync(
                It.IsAny<ProviderWebhookEventRecord>(),
                "SUCCEEDED",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProviderSessionOutcomeConflictException("cs_293285f3347f5496c48332d8"));

        var handler = CreateHandler(adapter, repository, providerSessions, reporter);
        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal("WEBHOOK_PROVIDER_SESSION_OUTCOME_CONFLICT", result.Code);
        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenAuthoritativeWebhookIsFirstSeen_PersistsEventReportsOutcomeAndReturnsAccepted()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        repository
            .Setup(x => x.ExistsByProviderEventIdAsync("PAYMONGO", "evt_test_009", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        repository
            .Setup(x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        reporter
            .Setup(x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(adapter, repository, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.False(result.Duplicate);
        Assert.False(result.Ignored);
        Assert.Equal("evt_test_009", result.Code);

        repository.Verify(
            x => x.AddAsync(
                It.Is<ProviderWebhookEventRecord>(r =>
                    r.ProviderCode == "PAYMONGO" &&
                    r.ProviderEventId == "evt_test_009" &&
                    r.ProviderEventType == "checkout_session.payment.paid" &&
                    r.ProviderReference == "cs_293285f3347f5496c48332d8" &&
                    r.ProviderSessionId == "cs_293285f3347f5496c48332d8" &&
                    r.PaymentAttemptId == Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076") &&
                    r.IsAuthentic &&
                    !r.IsDuplicate &&
                    !string.IsNullOrWhiteSpace(r.RawHeadersJson) &&
                    !string.IsNullOrWhiteSpace(r.RawBodyJson)),
                It.IsAny<CancellationToken>()),
            Times.Once);

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(
                It.Is<VerifiedPaymentOutcomeReport>(r =>
                    r.PaymentAttemptId == Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076") &&
                    r.ProviderCode == "PAYMONGO" &&
                    r.ProviderReference == "cs_293285f3347f5496c48332d8" &&
                    r.ProviderSessionId == "cs_293285f3347f5496c48332d8" &&
                    r.CanonicalStatus == "SUCCEEDED" &&
                    r.EventId == "evt_test_009" &&
                    r.IsTerminal &&
                    r.IsSuccess),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// Verifies that a verified provider failure is reported as evidence without being
    /// converted into successful payment finality by the Payment Orchestrator.
    /// </summary>
    [Fact]
    public async Task HandleAsync_WhenVerifiedTerminalFailureIsFirstSeen_ReportsFailedOutcomeWithoutSuccessFinality()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticTerminalFailureVerificationResult());

        repository
            .Setup(x => x.ExistsByProviderEventIdAsync("PAYMONGO", "evt_test_failed_009", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        repository
            .Setup(x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        reporter
            .Setup(x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(adapter, repository, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.False(result.Duplicate);
        Assert.False(result.Ignored);
        Assert.Equal("evt_test_failed_009", result.Code);

        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(
                It.Is<VerifiedPaymentOutcomeReport>(r =>
                    r.CanonicalStatus == "FAILED" &&
                    r.IsTerminal &&
                    !r.IsSuccess &&
                    r.EventId == "evt_test_failed_009"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(4999, "PHP", "WEBHOOK_AMOUNT_MISMATCH")]
    [InlineData(5000, "USD", "WEBHOOK_CURRENCY_MISMATCH")]
    public async Task HandleAsync_WhenWebhookAmountOrCurrencyDoesNotMatchProviderSession_ReturnsRejected(
        long expectedAmountMinor,
        string expectedCurrency,
        string expectedCode)
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync("PAYMONGO", "cs_293285f3347f5496c48332d8", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateProviderSessionRecord("PAYMONGO", "cs_293285f3347f5496c48332d8", expectedAmountMinor, expectedCurrency));

        var handler = CreateHandler(adapter, repository, providerSessions, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(expectedCode, result.Code);

        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);
        providerSessions.Verify(
            x => x.MarkWebhookOutcomeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenWebhookPaymentAttemptDoesNotMatchProviderSession_ReturnsRejected()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync("PAYMONGO", "cs_293285f3347f5496c48332d8", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateProviderSessionRecord(
                "PAYMONGO",
                "cs_293285f3347f5496c48332d8",
                paymentAttemptId: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")));

        var handler = CreateHandler(adapter, repository, providerSessions, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal("WEBHOOK_PAYMENT_ATTEMPT_MISMATCH", result.Code);

        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);
        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenProviderSessionIsUnknown_ReturnsRejected()
    {
        var adapter = new Mock<IPaymentProviderAdapter>(MockBehavior.Strict);
        var repository = new Mock<IProviderWebhookEventRepository>(MockBehavior.Strict);
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        var reporter = new Mock<ICentralPmsPaymentOutcomeReporter>(MockBehavior.Strict);

        adapter.SetupGet(x => x.ProviderCode).Returns("PAYMONGO");
        adapter.SetupGet(x => x.ProviderProduct).Returns("PAYMONGO_CHECKOUT_SESSION");
        adapter
            .Setup(x => x.VerifyWebhookAsync(It.IsAny<ProviderWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateAuthenticCheckoutSessionPaidVerificationResult());

        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync("PAYMONGO", "cs_293285f3347f5496c48332d8", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderSessionRecord?)null);

        var handler = CreateHandler(adapter, repository, providerSessions, reporter);

        var result = await handler.HandleAsync(CreateRequest(), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal("WEBHOOK_UNKNOWN_PROVIDER_SESSION", result.Code);

        repository.Verify(
            x => x.AddAsync(It.IsAny<ProviderWebhookEventRecord>(), It.IsAny<CancellationToken>()),
            Times.Never);
        reporter.Verify(
            x => x.ReportVerifiedOutcomeAsync(It.IsAny<VerifiedPaymentOutcomeReport>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static VerifyProviderWebhookHandler CreateHandler(
        Mock<IPaymentProviderAdapter> adapter,
        Mock<IProviderWebhookEventRepository> repository,
        Mock<ICentralPmsPaymentOutcomeReporter> reporter)
    {
        var providerSessions = new Mock<IProviderSessionRepository>(MockBehavior.Strict);
        providerSessions
            .Setup(x => x.FindByProviderSessionIdAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string providerCode, string providerSessionId, CancellationToken _) =>
                CreateProviderSessionRecord(providerCode, providerSessionId));
        providerSessions
            .Setup(x => x.MarkWebhookOutcomeAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new VerifyProviderWebhookHandler(
            NullLogger<VerifyProviderWebhookHandler>.Instance,
            adapter.Object,
            repository.Object,
            providerSessions.Object,
            reporter.Object);
    }

    private static VerifyProviderWebhookHandler CreateHandler(
        Mock<IPaymentProviderAdapter> adapter,
        Mock<IProviderWebhookEventRepository> repository,
        Mock<IProviderSessionRepository> providerSessions,
        Mock<ICentralPmsPaymentOutcomeReporter> reporter)
    {
        return new VerifyProviderWebhookHandler(
            NullLogger<VerifyProviderWebhookHandler>.Instance,
            adapter.Object,
            repository.Object,
            providerSessions.Object,
            reporter.Object);
    }

    private static ProviderSessionRecord CreateProviderSessionRecord(
        string providerCode,
        string providerSessionId,
        long amountMinor = 5000,
        string currency = "PHP",
        Guid? paymentAttemptId = null)
    {
        return new ProviderSessionRecord(
            Guid.Parse("10000000-0000-0000-0000-000000000001"),
            paymentAttemptId ?? Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076"),
            providerCode,
            "PAYMONGO_CHECKOUT_SESSION",
            providerSessionId,
            providerSessionId,
            "PENDING",
            "https://checkout.paymongo.test/session",
            null,
            DateTimeOffset.Parse("2026-04-06T10:30:00Z"),
            "test-idempotency-key",
            null,
            "{}",
            "{}",
            DateTimeOffset.Parse("2026-04-06T10:00:00Z"),
            amountMinor,
            currency);
    }

    private static ProviderWebhookRequest CreateRequest()
    {
        return new ProviderWebhookRequest(
            Headers: new Dictionary<string, string>
            {
                ["Paymongo-Signature"] = "t=123,v1=test"
            },
            RawBody: "{ \"data\": { \"id\": \"evt_test_009\" } }");
    }

    private static ProviderWebhookVerificationResult CreateNotAuthenticVerificationResult()
    {
        return new ProviderWebhookVerificationResult(
            IsAuthentic: false,
            EventId: "evt_test_009",
            EventType: "checkout_session.payment.paid",
            PaymentAttemptId: Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076"),
            ProviderReference: "cs_293285f3347f5496c48332d8",
            ProviderSessionId: "cs_293285f3347f5496c48332d8",
            CanonicalStatus: CanonicalPaymentOutcomeStatus.Succeeded,
            OccurredAtUtc: DateTimeOffset.Parse("2026-04-06T10:00:00Z"),
            AmountMinor: 5000,
            Currency: "PHP",
            IsTerminal: true,
            IsSuccess: true,
            RawAttributes: new Dictionary<string, string>
            {
                ["status"] = "SUCCEEDED",
                ["parking_session_id"] = "93e97f33-5849-4b9f-a83f-1080820103d8",
                ["requested_by_user_id"] = "9f2e5c61-4b6e-4d7d-9d2f-6b2a7a5f8c41"
            });
    }

    private static ProviderWebhookVerificationResult CreateAuthenticCheckoutSessionPaidVerificationResult()
    {
        return new ProviderWebhookVerificationResult(
            IsAuthentic: true,
            EventId: "evt_test_009",
            EventType: "checkout_session.payment.paid",
            PaymentAttemptId: Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076"),
            ProviderReference: "cs_293285f3347f5496c48332d8",
            ProviderSessionId: "cs_293285f3347f5496c48332d8",
            CanonicalStatus: CanonicalPaymentOutcomeStatus.Succeeded,
            OccurredAtUtc: DateTimeOffset.Parse("2026-04-06T10:00:00Z"),
            AmountMinor: 5000,
            Currency: "PHP",
            IsTerminal: true,
            IsSuccess: true,
            RawAttributes: new Dictionary<string, string>
            {
                ["status"] = "SUCCEEDED",
                ["parking_session_id"] = "93e97f33-5849-4b9f-a83f-1080820103d8",
                ["requested_by_user_id"] = "9f2e5c61-4b6e-4d7d-9d2f-6b2a7a5f8c41"
            });
    }

    private static ProviderWebhookVerificationResult CreateAuthenticPaymentPaidVerificationResult()
    {
        return new ProviderWebhookVerificationResult(
            IsAuthentic: true,
            EventId: "evt_test_009",
            EventType: "payment.paid",
            PaymentAttemptId: Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076"),
            ProviderReference: "pay_293285f3347f5496c48332d8",
            ProviderSessionId: "cs_293285f3347f5496c48332d8",
            CanonicalStatus: CanonicalPaymentOutcomeStatus.Succeeded,
            OccurredAtUtc: DateTimeOffset.Parse("2026-04-06T10:00:00Z"),
            AmountMinor: 5000,
            Currency: "PHP",
            IsTerminal: true,
            IsSuccess: true,
            RawAttributes: new Dictionary<string, string>
            {
                ["status"] = "SUCCEEDED"
            });
    }

    private static ProviderWebhookVerificationResult CreateAuthenticTerminalFailureVerificationResult()
    {
        return new ProviderWebhookVerificationResult(
            IsAuthentic: true,
            EventId: "evt_test_failed_009",
            EventType: "payment.failed",
            PaymentAttemptId: Guid.Parse("be88ff8e-90a7-45a7-bb7d-3505cfce9076"),
            ProviderReference: "pay_failed_293285f3347f5496c48332d8",
            ProviderSessionId: "cs_293285f3347f5496c48332d8",
            CanonicalStatus: CanonicalPaymentOutcomeStatus.Failed,
            OccurredAtUtc: DateTimeOffset.Parse("2026-04-06T10:00:00Z"),
            AmountMinor: 5000,
            Currency: "PHP",
            IsTerminal: true,
            IsSuccess: false,
            RawAttributes: new Dictionary<string, string>
            {
                ["status"] = "failed",
                ["parking_session_id"] = "93e97f33-5849-4b9f-a83f-1080820103d8",
                ["requested_by_user_id"] = "9f2e5c61-4b6e-4d7d-9d2f-6b2a7a5f8c41"
            });
    }
}
