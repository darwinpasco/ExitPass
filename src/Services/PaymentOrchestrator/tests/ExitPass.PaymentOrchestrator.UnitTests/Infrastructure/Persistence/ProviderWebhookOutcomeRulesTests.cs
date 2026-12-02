using ExitPass.PaymentOrchestrator.Application.Abstractions.Persistence;
using ExitPass.PaymentOrchestrator.Infrastructure.Persistence;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Persistence;

public sealed class ProviderWebhookOutcomeRulesTests
{
    [Fact]
    public void IsExactDuplicateEvidence_WhenAllPersistedEvidenceMatches_ReturnsTrue()
    {
        var incoming = CreateEvent();
        var persisted = ProviderWebhookPersistedEvidence.FromRecord(incoming);

        Assert.True(ProviderWebhookOutcomeRules.IsExactDuplicateEvidence(incoming, persisted));
    }

    [Fact]
    public void IsExactDuplicateEvidence_WhenPayloadChanges_ReturnsFalse()
    {
        var incoming = CreateEvent();
        var persisted = ProviderWebhookPersistedEvidence.FromRecord(incoming);

        Assert.False(ProviderWebhookOutcomeRules.IsExactDuplicateEvidence(
            incoming with { RawBodyJson = "{\"transaction_id\":\"altered\"}" },
            persisted));
    }

    [Fact]
    public void IsExactDuplicateEvidence_WhenOnlyVolatileTransportHeadersChange_ReturnsTrue()
    {
        var incoming = CreateEvent();
        var persisted = ProviderWebhookPersistedEvidence.FromRecord(incoming);
        var replay = incoming with
        {
            RawHeadersJson = "{\"date\":\"Wed, 02 Dec 2026 12:01:00 GMT\",\"traceparent\":\"00-new-trace\",\"x-forwarded-for\":\"10.0.0.2\"}"
        };

        Assert.True(ProviderWebhookOutcomeRules.IsExactDuplicateEvidence(replay, persisted));
    }

    [Fact]
    public void ResolveSessionTransition_WhenTerminalStatusRegresses_ThrowsConflict()
    {
        Assert.Throws<ProviderSessionOutcomeConflictException>(() =>
            ProviderWebhookOutcomeRules.ResolveSessionTransition(
                "PAID",
                "AUB-TXN-1",
                "FAILED",
                "AUB-TXN-1",
                "invoice-1"));
    }

    [Fact]
    public void ResolveSessionTransition_WhenTerminalReferenceChanges_ThrowsConflict()
    {
        Assert.Throws<ProviderSessionOutcomeConflictException>(() =>
            ProviderWebhookOutcomeRules.ResolveSessionTransition(
                "PAID",
                "AUB-TXN-1",
                "SUCCEEDED",
                "AUB-TXN-2",
                "invoice-1"));
    }

    [Fact]
    public void ResolveSessionTransition_WhenTerminalEvidenceIsIdentical_ReturnsNoOp()
    {
        var transition = ProviderWebhookOutcomeRules.ResolveSessionTransition(
            "PAID",
            "AUB-TXN-1",
            "SUCCEEDED",
            "AUB-TXN-1",
            "invoice-1");

        Assert.True(transition.IsNoOp);
        Assert.Equal("PAID", transition.SessionStatus);
        Assert.Equal("AUB-TXN-1", transition.ProviderReference);
    }

    [Fact]
    public void ResolveSessionTransition_WhenAubProvisionalOrderBecomesTerminal_ReplacesProvisionalReference()
    {
        var transition = ProviderWebhookOutcomeRules.ResolveSessionTransition(
            "PENDING",
            "EP_ORDER_0001",
            "SUCCEEDED",
            "AUB-TXN-1",
            "invoice-1");

        Assert.False(transition.IsNoOp);
        Assert.Equal("PAID", transition.SessionStatus);
        Assert.Equal("AUB-TXN-1", transition.ProviderReference);
    }

    private static ProviderWebhookEventRecord CreateEvent() =>
        new(
            Guid.Parse("10000000-0000-0000-0000-000000000001"),
            "AUB",
            "AUB-TXN-1",
            "aub.qrph.notification",
            "AUB-TXN-1",
            "invoice-1",
            Guid.Parse("20000000-0000-0000-0000-000000000002"),
            "{\"content-type\":\"application/xml\"}",
            "<xml><transaction_id>AUB-TXN-1</transaction_id></xml>",
            true,
            false,
            DateTimeOffset.Parse("2026-12-02T10:00:00Z"));
}
