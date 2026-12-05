using ExitPass.CentralPms.Application.Abstractions.Persistence;
using ExitPass.CentralPms.Application.Eventing;
using ExitPass.CentralPms.Application.FiscalReporting;
using ExitPass.CentralPms.Application.Observability;
using ExitPass.CentralPms.Application.PaymentAttempts;
using ExitPass.CentralPms.Application.PaymentAttempts.Commands;
using ExitPass.CentralPms.Application.PaymentAttempts.Results;
using ExitPass.CentralPms.Domain.Common;
using ExitPass.CentralPms.Domain.PaymentAttempts;
using ExitPass.CentralPms.Domain.PaymentAttempts.Exceptions;
using ExitPass.CentralPms.Domain.PaymentAttempts.Policies;
using ExitPass.CentralPms.Domain.Sessions;
using ExitPass.CentralPms.Domain.Sessions.Exceptions;
using ExitPass.CentralPms.Domain.Tariffs;
using ExitPass.CentralPms.Domain.Tariffs.Exceptions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

/// <summary>
/// Unit tests for <see cref="CreateOrReusePaymentAttemptHandler"/>.
///
/// BRD:
/// - 9.9 Payment Initiation
/// - 9.21 Audit and Traceability
/// - 10.7.4 One Active Payment Attempt Per Session
///
/// SDD:
/// - 6.3 Initiate Payment Attempt
/// - 8.3 PaymentAttempt State Machine
///
/// Invariants Enforced:
/// - Only eligible parking sessions may enter the payment-attempt creation path
/// - Tariff snapshot existence is required before DB-backed create-or-reuse execution
/// - DB outcome codes must be translated into deterministic domain behavior
/// - Observability dependencies must not alter business outcomes under test
/// </summary>
public sealed class CreateOrReusePaymentAttemptHandlerTests
{
    private static readonly Guid ParkingSessionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TariffSnapshotId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid AlternateTariffSnapshotId = Guid.Parse("22222222-2222-2222-2222-222222222223");
    private static readonly Guid PaymentAttemptId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid CorrelationId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid SiteId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset Now = new(2026, 3, 31, 5, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Verifies that a CREATED DB outcome maps into a created result with provider handoff details.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_returns_created_result_when_db_routine_creates_attempt()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(
                Arg.Is<CreateOrReusePaymentAttemptDbRequest>(r =>
                    r.ParkingSessionId == ParkingSessionId &&
                    r.TariffSnapshotId == TariffSnapshotId &&
                    r.PaymentProviderCode == "GCASH" &&
                    r.PaymentMethodCode == "GCASH" &&
                    r.IdempotencyKey == "idem-001" &&
                    r.CorrelationId == CorrelationId &&
                    r.RequestedBy == "unit-test" &&
                    r.RequestedAt == Now),
                Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "INITIATED",
                PaymentProviderCode = "GCASH",
                WasReused = false,
                OutcomeCode = "CREATED",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = "idem-001"
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Is<PaymentProvider>(p => p.Code == "GCASH"), PaymentAttemptId)
            .Returns(new ProviderHandoffResult
            {
                Type = "REDIRECT",
                Url = "/payments/gcash/33333333-3333-3333-3333-333333333333",
                ExpiresAt = Now.AddMinutes(15)
            });

        var sut = fixture.CreateSut();

        var result = await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        result.PaymentAttemptId.Should().Be(PaymentAttemptId);
        result.ParkingSessionId.Should().Be(ParkingSessionId);
        result.TariffSnapshotId.Should().Be(TariffSnapshotId);
        result.AttemptStatus.Should().Be("INITIATED");
        result.PaymentProviderCode.Should().Be("GCASH");
        result.WasReused.Should().BeFalse();
        result.ProviderHandoff.Type.Should().Be("REDIRECT");
        result.ProviderHandoff.Url.Should().Be("/payments/gcash/33333333-3333-3333-3333-333333333333");
    }

    /// <summary>
    /// Verifies that a supported provider alias is canonicalized before the authoritative DB routine is invoked.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_normalizes_aub_qrph_provider_before_db_routine()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(
                Arg.Any<CreateOrReusePaymentAttemptDbRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "REQUESTED",
                PaymentProviderCode = "AUB_QRPH",
                WasReused = false,
                OutcomeCode = "CREATED",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = "idem-aub-normalized"
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Is<PaymentProvider>(provider => provider.Code == "AUB_QRPH"), PaymentAttemptId)
            .Returns(new ProviderHandoffResult
            {
                Type = "QR",
                ExpiresAt = Now.AddMinutes(15)
            });

        var result = await fixture.CreateSut().ExecuteAsync(
            CreateCommand("idem-aub-normalized", " aub_qrph ", "QRPH"),
            CancellationToken.None);

        result.PaymentProviderCode.Should().Be("AUB_QRPH");
        await fixture.PaymentAttemptDbRoutineGateway.Received(1)
            .CreateOrReusePaymentAttemptAsync(
                Arg.Is<CreateOrReusePaymentAttemptDbRequest>(request =>
                    request.PaymentProviderCode == "AUB_QRPH"),
                Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that a CREATED DB outcome publishes PaymentAttemptCreated with required envelope metadata.
    /// </summary>
    [Fact]
    public async Task CreatePaymentAttempt_WhenCreated_PublishesPaymentAttemptCreated()
    {
        var fixture = CreateSuccessfulFixture(wasReused: false, outcomeCode: "CREATED");
        var sut = fixture.CreateSut();

        var result = await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        fixture.EventPublisher.Published.Should().ContainSingle();
        var envelope = fixture.EventPublisher.Published.Single();
        envelope.EventType.Should().Be(IntegrationEventTypes.PaymentAttemptCreated);
        envelope.AggregateId.Should().Be(result.PaymentAttemptId.ToString());
        envelope.AggregateType.Should().Be(nameof(PaymentAttempt));
        envelope.CorrelationId.Should().Be(CorrelationId);
        envelope.EventId.Should().NotBeEmpty();
        envelope.SchemaVersion.Should().Be(1);
        envelope.Payload.Should().BeOfType<PaymentAttemptCreatedPayload>()
            .Which.Should().Match<PaymentAttemptCreatedPayload>(payload =>
                payload.PaymentAttemptId == PaymentAttemptId &&
                payload.ParkingSessionId == ParkingSessionId &&
                payload.TariffSnapshotId == TariffSnapshotId &&
                payload.NetPayableMinorUnits == 10000 &&
                payload.Currency == "PHP" &&
                payload.ProviderCode == "GCASH" &&
                payload.Status == "INITIATED");
    }

    /// <summary>
    /// Verifies that a REUSED DB outcome maps into a reused result.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_returns_reused_result_when_db_routine_reuses_attempt()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "INITIATED",
                PaymentProviderCode = "GCASH",
                WasReused = true,
                OutcomeCode = "REUSED",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = "idem-001"
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Any<PaymentProvider>(), Arg.Any<Guid>())
            .Returns(new ProviderHandoffResult
            {
                Type = "REDIRECT",
                Url = "/payments/gcash/33333333-3333-3333-3333-333333333333",
                ExpiresAt = Now.AddMinutes(15)
            });

        var sut = fixture.CreateSut();

        var result = await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        result.PaymentAttemptId.Should().Be(PaymentAttemptId);
        result.WasReused.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that a REUSED DB outcome publishes PaymentAttemptReused.
    /// </summary>
    [Fact]
    public async Task CreatePaymentAttempt_WhenReused_PublishesPaymentAttemptReused()
    {
        var fixture = CreateSuccessfulFixture(wasReused: true, outcomeCode: "REUSED_BY_IDEMPOTENCY_KEY");
        var sut = fixture.CreateSut();

        var result = await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        result.WasReused.Should().BeTrue();
        fixture.EventPublisher.Published.Should().ContainSingle();
        var envelope = fixture.EventPublisher.Published.Single();
        envelope.EventType.Should().Be(IntegrationEventTypes.PaymentAttemptReused);
        envelope.CorrelationId.Should().Be(CorrelationId);
        envelope.Payload.Should().BeOfType<PaymentAttemptReusedPayload>()
            .Which.Should().Match<PaymentAttemptReusedPayload>(payload =>
                payload.PaymentAttemptId == PaymentAttemptId &&
                payload.ParkingSessionId == ParkingSessionId &&
                payload.TariffSnapshotId == TariffSnapshotId &&
                payload.Status == "INITIATED" &&
                payload.ReuseReason == "REUSED_BY_IDEMPOTENCY_KEY");
    }

    /// <summary>
    /// Verifies that a rejected create-or-reuse request does not publish created or reused success events.
    /// </summary>
    [Fact]
    public async Task CreatePaymentAttempt_WhenRejected_DoesNotPublishCreatedOrReused()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns((ParkingSession?)null);

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        await act.Should().ThrowAsync<ParkingSessionNotFoundException>();
        fixture.EventPublisher.Published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that a successful payment-attempt event preserves the request correlation identifier.
    /// </summary>
    [Fact]
    public async Task CreatePaymentAttempt_PublishedEventContainsCorrelationId()
    {
        var fixture = CreateSuccessfulFixture(wasReused: false, outcomeCode: "CREATED");
        var sut = fixture.CreateSut();

        await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        fixture.EventPublisher.Published.Single().CorrelationId.Should().Be(CorrelationId);
    }

    /// <summary>
    /// Verifies that event envelopes include the required metadata fields.
    /// </summary>
    [Fact]
    public void EventEnvelope_ContainsRequiredMetadata()
    {
        var envelope = new IntegrationEventEnvelope
        {
            EventType = IntegrationEventTypes.PaymentAttemptCreated,
            OccurredAtUtc = Now,
            CorrelationId = CorrelationId,
            AggregateId = PaymentAttemptId.ToString(),
            AggregateType = nameof(PaymentAttempt),
            Payload = new { PaymentAttemptId }
        };

        envelope.EventId.Should().NotBeEmpty();
        envelope.EventType.Should().NotBeNullOrWhiteSpace();
        envelope.OccurredAtUtc.Should().Be(Now);
        envelope.CorrelationId.Should().Be(CorrelationId);
        envelope.AggregateId.Should().Be(PaymentAttemptId.ToString());
        envelope.AggregateType.Should().Be(nameof(PaymentAttempt));
        envelope.SchemaVersion.Should().Be(1);
        envelope.Payload.Should().NotBeNull();
    }

    /// <summary>
    /// Verifies that an active-attempt DB rejection becomes a deterministic conflict exception.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_active_payment_attempt_already_exists_when_db_routine_rejects_conflict()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "INITIATED",
                PaymentProviderCode = "GCASH",
                WasReused = false,
                OutcomeCode = "REJECTED_ACTIVE_ATTEMPT_EXISTS",
                FailureCode = "ACTIVE_PAYMENT_ATTEMPT_EXISTS",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = "idem-002"
            });

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-002"), CancellationToken.None);

        await act.Should().ThrowAsync<ActivePaymentAttemptAlreadyExistsException>();
    }

    /// <summary>
    /// Verifies that a missing parking session is rejected before DB-backed create-or-reuse execution.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_parking_session_not_found_when_session_does_not_exist()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns((ParkingSession?)null);

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        await act.Should().ThrowAsync<ParkingSessionNotFoundException>();
    }

    /// <summary>
    /// Verifies that a missing tariff snapshot is rejected before DB-backed create-or-reuse execution.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_tariff_snapshot_not_found_when_snapshot_does_not_exist()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns((TariffSnapshot?)null);

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        await act.Should().ThrowAsync<TariffSnapshotNotFoundException>();
    }

    /// <summary>
    /// Verifies that payment creation rejects a submitted original snapshot after an APPLIED statutory discount exists.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_stale_tariff_snapshot_when_applied_payable_basis_requires_different_snapshot()
    {
        var fixture = CreateFixture();
        var appliedTariffSnapshotId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var applicationId = Guid.Parse("66666666-6666-6666-6666-666666666666");

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.TariffSnapshotReadRepository
            .GetEffectiveAppliedTariffSnapshotAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(new EffectiveTariffSnapshotResolution
            {
                ParkingSessionId = ParkingSessionId,
                StatutoryDiscountApplicationId = applicationId,
                OriginalTariffSnapshotId = TariffSnapshotId,
                AppliedTariffSnapshotId = appliedTariffSnapshotId,
                IsValid = true
            });

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-stale"), CancellationToken.None);

        var assertion = await act.Should().ThrowAsync<StaleTariffSnapshotException>();
        assertion.Which.SubmittedTariffSnapshotId.Should().Be(TariffSnapshotId);
        assertion.Which.EffectiveTariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        assertion.Which.StatutoryDiscountApplicationId.Should().Be(applicationId);

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies a consumed snapshot tied only to failed attempts is surfaced as a refresh-required basis.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_payable_basis_refresh_required_when_consumed_snapshot_was_only_failed_attempt()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.TariffSnapshotReadRepository
            .WasConsumedOnlyByFailedPaymentAttemptAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-consumed-failed"), CancellationToken.None);

        var assertion = await act.Should().ThrowAsync<PayableBasisRefreshRequiredException>();
        assertion.Which.SubmittedTariffSnapshotId.Should().Be(TariffSnapshotId);
        assertion.Which.ParkingSessionId.Should().Be(ParkingSessionId);

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies an expired ACTIVE snapshot is surfaced as refresh-required instead of generic tariff invalid.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_payable_basis_refresh_required_when_active_snapshot_is_expired()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Active, Now.AddMinutes(-1)));

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-expired-active"), CancellationToken.None);

        var assertion = await act.Should().ThrowAsync<PayableBasisRefreshRequiredException>();
        assertion.Which.SubmittedTariffSnapshotId.Should().Be(TariffSnapshotId);
        assertion.Which.ParkingSessionId.Should().Be(ParkingSessionId);
        assertion.Which.Message.Should().Contain("expired");

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies an EXPIRED unconsumed snapshot is surfaced as refresh-required instead of generic tariff invalid.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_payable_basis_refresh_required_when_snapshot_status_is_expired_without_attempt()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Expired, Now.AddMinutes(-1)));

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-expired-status"), CancellationToken.None);

        var assertion = await act.Should().ThrowAsync<PayableBasisRefreshRequiredException>();
        assertion.Which.SubmittedTariffSnapshotId.Should().Be(TariffSnapshotId);
        assertion.Which.ParkingSessionId.Should().Be(ParkingSessionId);
        assertion.Which.Message.Should().Contain("expired");

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that payment creation fails closed when APPLIED payable-basis state is invalid.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_effective_payable_basis_invalid_when_applied_snapshot_is_invalid()
    {
        var fixture = CreateFixture();
        var applicationId = Guid.Parse("66666666-6666-6666-6666-666666666666");

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.TariffSnapshotReadRepository
            .GetEffectiveAppliedTariffSnapshotAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(new EffectiveTariffSnapshotResolution
            {
                ParkingSessionId = ParkingSessionId,
                StatutoryDiscountApplicationId = applicationId,
                OriginalTariffSnapshotId = TariffSnapshotId,
                AppliedTariffSnapshotId = null,
                IsValid = false,
                InvalidReasonCode = "APPLIED_TARIFF_SNAPSHOT_MISSING"
            });

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-invalid-effective"), CancellationToken.None);

        var assertion = await act.Should().ThrowAsync<EffectivePayableBasisInvalidException>();
        assertion.Which.ParkingSessionId.Should().Be(ParkingSessionId);
        assertion.Which.StatutoryDiscountApplicationId.Should().Be(applicationId);
        assertion.Which.ReasonCode.Should().Be("APPLIED_TARIFF_SNAPSHOT_MISSING");

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies idempotent replay can reuse an existing attempt before a consumed applied snapshot is rejected.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_reuses_matching_idempotency_before_invalid_effective_basis_rejection()
    {
        var fixture = CreateFixture();
        var applicationId = Guid.Parse("66666666-6666-6666-6666-666666666666");

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync("idem-replay-consumed", Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord());

        fixture.TariffSnapshotReadRepository
            .GetEffectiveAppliedTariffSnapshotAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(new EffectiveTariffSnapshotResolution
            {
                ParkingSessionId = ParkingSessionId,
                StatutoryDiscountApplicationId = applicationId,
                OriginalTariffSnapshotId = AlternateTariffSnapshotId,
                AppliedTariffSnapshotId = TariffSnapshotId,
                IsValid = false,
                InvalidReasonCode = "APPLIED_TARIFF_SNAPSHOT_INVALID"
            });

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "REQUESTED",
                PaymentProviderCode = "GCASH",
                WasReused = true,
                OutcomeCode = "REUSED_BY_IDEMPOTENCY_KEY",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = "idem-replay-consumed"
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Any<PaymentProvider>(), PaymentAttemptId)
            .Returns(new ProviderHandoffResult
            {
                Type = "REDIRECT",
                Url = "/payments/gcash/33333333-3333-3333-3333-333333333333",
                ExpiresAt = Now.AddMinutes(15)
            });

        var sut = fixture.CreateSut();

        var result = await sut.ExecuteAsync(CreateCommand("idem-replay-consumed"), CancellationToken.None);

        result.PaymentAttemptId.Should().Be(PaymentAttemptId);
        result.WasReused.Should().BeTrue();

        await fixture.TariffSnapshotReadRepository
            .DidNotReceive()
            .GetEffectiveAppliedTariffSnapshotAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that canonical AUB QRPh replay matches its persisted AUB QRPh rail identity.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_reuses_aub_qrph_attempt_when_persisted_rail_matches()
    {
        const string idempotencyKey = "idem-aub-replay";
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync(idempotencyKey, Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(
                idempotencyKey: idempotencyKey,
                railCode: "AUB_QRPH",
                providerCode: "AUB"));

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(
                Arg.Any<CreateOrReusePaymentAttemptDbRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "REQUESTED",
                PaymentProviderCode = "AUB_QRPH",
                WasReused = true,
                OutcomeCode = "REUSED_BY_IDEMPOTENCY_KEY",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = idempotencyKey
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Is<PaymentProvider>(provider => provider.Code == "AUB_QRPH"), PaymentAttemptId)
            .Returns(new ProviderHandoffResult
            {
                Type = "QR",
                ExpiresAt = Now.AddMinutes(15)
            });

        var result = await fixture.CreateSut().ExecuteAsync(
            CreateCommand(idempotencyKey, "AUB_QRPH", "QRPH"),
            CancellationToken.None);

        result.PaymentAttemptId.Should().Be(PaymentAttemptId);
        result.WasReused.Should().BeTrue();
        await fixture.PaymentAttemptDbRoutineGateway.Received(1)
            .CreateOrReusePaymentAttemptAsync(
                Arg.Is<CreateOrReusePaymentAttemptDbRequest>(request =>
                    request.PaymentProviderCode == "AUB_QRPH"),
                Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that the AUB QRPh alias cannot replay an AUB card-cashier attempt.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_rejects_aub_qrph_replay_when_persisted_rail_is_aub_card()
    {
        const string idempotencyKey = "idem-aub-card-conflict";
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync(idempotencyKey, Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(
                idempotencyKey: idempotencyKey,
                railCode: "AUB_CARD_CASHIER_DEV",
                providerCode: "AUB"));

        var act = () => fixture.CreateSut().ExecuteAsync(
            CreateCommand(idempotencyKey, "AUB_QRPH", "QRPH"),
            CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyConflictException>();
        await fixture.PaymentAttemptDbRoutineGateway.DidNotReceiveWithAnyArgs()
            .CreateOrReusePaymentAttemptAsync(default!, default);
    }

    /// <summary>
    /// Verifies that the retired environment-suffixed AUB QRPh rail cannot be treated as the canonical rail on replay.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_rejects_aub_qrph_replay_when_persisted_rail_uses_legacy_environment_suffix()
    {
        const string idempotencyKey = "idem-aub-legacy-rail-conflict";
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync(idempotencyKey, Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(
                idempotencyKey: idempotencyKey,
                railCode: "AUB_QRPH_DEV",
                providerCode: "AUB"));

        var act = () => fixture.CreateSut().ExecuteAsync(
            CreateCommand(idempotencyKey, "AUB_QRPH", "QRPH"),
            CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyConflictException>();
        await fixture.PaymentAttemptDbRoutineGateway.DidNotReceiveWithAnyArgs()
            .CreateOrReusePaymentAttemptAsync(default!, default);
    }

    /// <summary>
    /// Verifies that only the established non-AUB methods retain compatibility with PayMongo-backed rails.
    /// </summary>
    [Theory]
    [InlineData("GCASH")]
    [InlineData("MAYA")]
    [InlineData("CARD")]
    [InlineData("BANK")]
    [InlineData("PAYMONGO_CHECKOUT_SESSION")]
    public async Task ExecuteAsync_reuses_supported_paymongo_alias_when_persisted_rail_is_paymongo(
        string paymentProviderCode)
    {
        var idempotencyKey = $"idem-paymongo-alias-{paymentProviderCode.ToLowerInvariant()}";
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync(idempotencyKey, Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(
                idempotencyKey: idempotencyKey,
                railCode: "PAYMONGO_QRPH_DEV",
                providerCode: "PAYMONGO"));

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(
                Arg.Any<CreateOrReusePaymentAttemptDbRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "REQUESTED",
                PaymentProviderCode = paymentProviderCode,
                WasReused = true,
                OutcomeCode = "REUSED_BY_IDEMPOTENCY_KEY",
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = idempotencyKey
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Any<PaymentProvider>(), PaymentAttemptId)
            .Returns(new ProviderHandoffResult
            {
                Type = "REDIRECT",
                ExpiresAt = Now.AddMinutes(15)
            });

        var result = await fixture.CreateSut().ExecuteAsync(
            CreateCommand(idempotencyKey, paymentProviderCode, paymentProviderCode),
            CancellationToken.None);

        result.PaymentAttemptId.Should().Be(PaymentAttemptId);
        result.WasReused.Should().BeTrue();
        await fixture.PaymentAttemptDbRoutineGateway.Received(1)
            .CreateOrReusePaymentAttemptAsync(
                Arg.Is<CreateOrReusePaymentAttemptDbRequest>(request =>
                    request.PaymentProviderCode == paymentProviderCode),
                Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that AUB methods never reuse a PayMongo-backed attempt.
    /// </summary>
    [Theory]
    [InlineData("AUB_QRPH")]
    [InlineData("AUB_CARD_CASHIER")]
    public async Task ExecuteAsync_rejects_aub_replay_when_persisted_rail_is_paymongo(
        string paymentProviderCode)
    {
        var idempotencyKey = $"idem-aub-paymongo-conflict-{paymentProviderCode.ToLowerInvariant()}";
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync(idempotencyKey, Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(
                idempotencyKey: idempotencyKey,
                railCode: "PAYMONGO_QRPH_DEV",
                providerCode: "PAYMONGO"));

        var act = () => fixture.CreateSut().ExecuteAsync(
            CreateCommand(idempotencyKey, paymentProviderCode, paymentProviderCode),
            CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyConflictException>();
        await fixture.PaymentAttemptDbRoutineGateway.DidNotReceiveWithAnyArgs()
            .CreateOrReusePaymentAttemptAsync(default!, default);
    }

    /// <summary>
    /// Verifies same idempotency key with a different tariff snapshot is rejected before DB reuse.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_idempotency_conflict_when_replay_tariff_snapshot_differs()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync("idem-mismatch-tariff", Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(idempotencyKey: "idem-mismatch-tariff", tariffSnapshotId: AlternateTariffSnapshotId));

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-mismatch-tariff"), CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyConflictException>();

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies same idempotency key with a different payment provider is rejected before DB reuse.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_idempotency_conflict_when_replay_payment_provider_differs()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot(TariffSnapshotStatus.Consumed));

        fixture.PaymentAttemptReplayReadRepository
            .GetByIdempotencyKeyAsync("idem-mismatch-provider", Arg.Any<CancellationToken>())
            .Returns(CreateReplayRecord(
                idempotencyKey: "idem-mismatch-provider",
                railCode: "MAYA",
                providerCode: "OTHER_PROVIDER"));

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-mismatch-provider"), CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyConflictException>();

        await fixture.PaymentAttemptDbRoutineGateway
            .DidNotReceive()
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that a non-eligible parking session is rejected before DB-backed create-or-reuse execution.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_when_session_is_not_eligible_for_payment_attempt_creation()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.ExitAuthorized));

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not eligible for payment attempt creation*");
    }

    /// <summary>
    /// Verifies that an idempotency-conflict DB rejection becomes a deterministic exception.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_throws_idempotency_conflict_when_db_routine_rejects_semantic_conflict()
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "INITIATED",
                PaymentProviderCode = "GCASH",
                WasReused = false,
                OutcomeCode = "REJECTED_IDEMPOTENCY_CONFLICT",
                FailureCode = "IDEMPOTENCY_CONFLICT",
                IdempotencyKey = "idem-001"
            });

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyConflictException>();
    }

    /// <summary>
    /// Verifies that DB snapshot-rejection outcomes become deterministic tariff snapshot eligibility exceptions.
    /// </summary>
    /// <param name="outcomeCode">The DB outcome code to translate.</param>
    [Theory]
    [InlineData("REJECTED_SNAPSHOT_INVALID")]
    [InlineData("REJECTED_SNAPSHOT_EXPIRED")]
    [InlineData("REJECTED_SNAPSHOT_ALREADY_BOUND")]
    [InlineData("REJECTED_SNAPSHOT_SESSION_MISMATCH")]
    [InlineData("TARIFF_SNAPSHOT_NOT_ELIGIBLE")]
    public async Task ExecuteAsync_throws_tariff_snapshot_not_eligible_when_db_routine_rejects_snapshot(string outcomeCode)
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                OutcomeCode = outcomeCode,
                FailureCode = "TARIFF_SNAPSHOT_INVALID",
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                IdempotencyKey = "idem-001"
            });

        var sut = fixture.CreateSut();

        var act = async () => await sut.ExecuteAsync(CreateCommand("idem-001"), CancellationToken.None);

        await act.Should().ThrowAsync<TariffSnapshotNotEligibleException>();
    }

    [Fact]
    public async Task ExecuteAsync_WhenFiscalBusinessDateIsNotOpen_RejectsBeforeAttemptOrProviderHandoff()
    {
        var fixture = CreateFixture(withAdmissionGate: true);
        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired, SiteId.ToString()));
        fixture.FiscalAdmissionGate!
            .AcquireOpenAsync(SiteId, CorrelationId, "unit-test", Arg.Any<CancellationToken>())
            .Returns<Task<IFiscalBusinessDateAdmissionLease>>(_ => throw new FiscalBusinessDateAdmissionException(
                FiscalBusinessDateAdmissionCodes.NotOpen,
                "Payment acceptance is unavailable because no fiscal business date is OPEN."));

        var act = () => fixture.CreateSut().ExecuteAsync(CreateCommand("idem-closed"), CancellationToken.None);

        await act.Should().ThrowAsync<FiscalBusinessDateAdmissionException>()
            .Where(exception => exception.Code == FiscalBusinessDateAdmissionCodes.NotOpen);
        await fixture.PaymentAttemptDbRoutineGateway.DidNotReceiveWithAnyArgs()
            .CreateOrReusePaymentAttemptAsync(default!, default);
        fixture.ProviderHandoffFactory.DidNotReceiveWithAnyArgs()
            .CreatePlaceholder(default!, default);
    }

    /// <summary>
    /// Creates a canonical command for create-or-reuse payment attempt tests.
    /// </summary>
    /// <param name="idempotencyKey">The idempotency key to use in the test command.</param>
    /// <param name="paymentProviderCode">Provider code supplied by the caller.</param>
    /// <param name="paymentMethodCode">Customer-selected payment method code.</param>
    /// <returns>A populated <see cref="CreateOrReusePaymentAttemptCommand"/>.</returns>
    private static CreateOrReusePaymentAttemptCommand CreateCommand(
        string idempotencyKey,
        string paymentProviderCode = "GCASH",
        string? paymentMethodCode = "GCASH")
    {
        return new CreateOrReusePaymentAttemptCommand
        {
            ParkingSessionId = ParkingSessionId,
            TariffSnapshotId = TariffSnapshotId,
            PaymentProviderCode = paymentProviderCode,
            PaymentMethodCode = paymentMethodCode,
            IdempotencyKey = idempotencyKey,
            CorrelationId = CorrelationId,
            RequestedBy = "unit-test"
        };
    }

    /// <summary>
    /// Creates a canonical rehydrated parking session for tests.
    /// </summary>
    /// <param name="status">The parking session status to assign.</param>
    /// <returns>A rehydrated <see cref="ParkingSession"/> instance.</returns>
    private static ParkingSession CreateParkingSession(ParkingSessionStatus status, string siteId = "SITE-TEST-001")
    {
        return ParkingSession.Rehydrate(
            parkingSessionId: ParkingSessionId,
            siteGroupId: "SG-TEST-001",
            siteId: siteId,
            vendorSystemCode: "VENDOR-TEST-001",
            vendorSessionRef: "VSESSION-001",
            identifierType: "PLATE",
            plateNumber: "ABC1234",
            ticketNumber: null,
            entryTimestamp: Now.AddHours(-2),
            sessionStatus: status);
    }

    /// <summary>
    /// Creates a canonical rehydrated tariff snapshot for tests.
    /// </summary>
    /// <returns>A rehydrated <see cref="TariffSnapshot"/> instance.</returns>
    private static TariffSnapshot CreateTariffSnapshot(
        TariffSnapshotStatus snapshotStatus = TariffSnapshotStatus.Active,
        DateTimeOffset? expiresAt = null)
    {
        return TariffSnapshot.Rehydrate(
            tariffSnapshotId: TariffSnapshotId,
            parkingSessionId: ParkingSessionId,
            sourceType: TariffSnapshotSourceType.Base,
            grossAmount: 100m,
            statutoryDiscountAmount: 0m,
            couponDiscountAmount: 0m,
            netPayable: 100m,
            currencyCode: "PHP",
            baseFeeAmount: 100m,
            tariffVersionReference: "TVR-001",
            policyVersionReference: null,
            calculatedAt: Now,
            expiresAt: expiresAt ?? Now.AddMinutes(30),
            snapshotStatus: snapshotStatus,
            supersedesTariffSnapshotId: null,
            consumedByPaymentAttemptId: null);
    }

    private static PaymentAttemptReplayRecord CreateReplayRecord(
        Guid? parkingSessionId = null,
        Guid? tariffSnapshotId = null,
        string railCode = "GCASH",
        string providerCode = "PAYMONGO",
        decimal amount = 100m,
        string currencyCode = "PHP",
        string idempotencyKey = "idem-replay-consumed")
    {
        return new PaymentAttemptReplayRecord
        {
            PaymentAttemptId = PaymentAttemptId,
            ParkingSessionId = parkingSessionId ?? ParkingSessionId,
            TariffSnapshotId = tariffSnapshotId ?? TariffSnapshotId,
            IdempotencyKey = idempotencyKey,
            RailCode = railCode,
            ProviderCode = providerCode,
            Amount = amount,
            CurrencyCode = currencyCode
        };
    }

    /// <summary>
    /// Creates a fully substituted fixture for create-or-reuse payment attempt handler tests.
    /// </summary>
    /// <returns>A populated <see cref="Fixture"/> record.</returns>
    private static Fixture CreateFixture(bool withAdmissionGate = false)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var fiscalAdmissionGate = withAdmissionGate
            ? Substitute.For<IFiscalBusinessDateAdmissionGate>()
            : null;
        fiscalAdmissionGate?.AcquireOpenAsync(
                Arg.Any<Guid>(),
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IFiscalBusinessDateAdmissionLease>(new NoopAdmissionLease()));

        return new Fixture(
            Substitute.For<IParkingSessionReadRepository>(),
            Substitute.For<ITariffSnapshotReadRepository>(),
            Substitute.For<IPaymentAttemptReplayReadRepository>(),
            Substitute.For<IPaymentAttemptDbRoutineGateway>(),
            Substitute.For<IPaymentAttemptCreationPolicy>(),
            Substitute.For<IProviderHandoffFactory>(),
            new RecordingIntegrationEventPublisher(),
            clock,
            new CentralPmsMetrics(),
            fiscalAdmissionGate);
    }

    /// <summary>
    /// Creates a fixture for successful created or reused payment attempt outcomes.
    /// </summary>
    /// <param name="wasReused">Whether the DB routine should return a reused attempt.</param>
    /// <param name="outcomeCode">DB outcome code to return.</param>
    /// <returns>A configured fixture.</returns>
    private static Fixture CreateSuccessfulFixture(bool wasReused, string outcomeCode)
    {
        var fixture = CreateFixture();

        fixture.ParkingSessionReadRepository
            .GetByIdAsync(ParkingSessionId, Arg.Any<CancellationToken>())
            .Returns(CreateParkingSession(ParkingSessionStatus.PaymentRequired));

        fixture.TariffSnapshotReadRepository
            .GetByIdAsync(TariffSnapshotId, Arg.Any<CancellationToken>())
            .Returns(CreateTariffSnapshot());

        fixture.PaymentAttemptDbRoutineGateway
            .CreateOrReusePaymentAttemptAsync(Arg.Any<CreateOrReusePaymentAttemptDbRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateOrReusePaymentAttemptDbResult
            {
                PaymentAttemptId = PaymentAttemptId,
                ParkingSessionId = ParkingSessionId,
                TariffSnapshotId = TariffSnapshotId,
                AttemptStatus = "INITIATED",
                PaymentProviderCode = "GCASH",
                WasReused = wasReused,
                OutcomeCode = outcomeCode,
                GrossAmountSnapshot = 100m,
                StatutoryDiscountSnapshot = 0m,
                CouponDiscountSnapshot = 0m,
                NetAmountDueSnapshot = 100m,
                CurrencyCode = "PHP",
                TariffVersionReference = "TVR-001",
                IdempotencyKey = "idem-001"
            });

        fixture.ProviderHandoffFactory
            .CreatePlaceholder(Arg.Any<PaymentProvider>(), PaymentAttemptId)
            .Returns(new ProviderHandoffResult
            {
                Type = "REDIRECT",
                Url = "/payments/gcash/33333333-3333-3333-3333-333333333333",
                ExpiresAt = Now.AddMinutes(15)
            });

        return fixture;
    }

    /// <summary>
    /// Encapsulates substituted dependencies and the system-under-test factory for these tests.
    /// </summary>
    /// <param name="ParkingSessionReadRepository">Parking session repository substitute.</param>
    /// <param name="TariffSnapshotReadRepository">Tariff snapshot repository substitute.</param>
    /// <param name="PaymentAttemptReplayReadRepository">Payment-attempt replay repository substitute.</param>
    /// <param name="PaymentAttemptDbRoutineGateway">Payment attempt DB routine gateway substitute.</param>
    /// <param name="PaymentAttemptCreationPolicy">Payment attempt creation policy substitute.</param>
    /// <param name="ProviderHandoffFactory">Provider handoff factory substitute.</param>
    /// <param name="EventPublisher">Recording integration event publisher.</param>
    /// <param name="SystemClock">System clock substitute.</param>
    /// <param name="Metrics">Central PMS business metrics instance.</param>
    private sealed record Fixture(
        IParkingSessionReadRepository ParkingSessionReadRepository,
        ITariffSnapshotReadRepository TariffSnapshotReadRepository,
        IPaymentAttemptReplayReadRepository PaymentAttemptReplayReadRepository,
        IPaymentAttemptDbRoutineGateway PaymentAttemptDbRoutineGateway,
        IPaymentAttemptCreationPolicy PaymentAttemptCreationPolicy,
        IProviderHandoffFactory ProviderHandoffFactory,
        RecordingIntegrationEventPublisher EventPublisher,
        ISystemClock SystemClock,
        CentralPmsMetrics Metrics,
        IFiscalBusinessDateAdmissionGate? FiscalAdmissionGate)
    {
        /// <summary>
        /// Creates the system under test using substituted dependencies, shared metrics, and no-op logging.
        /// </summary>
        /// <returns>A configured <see cref="CreateOrReusePaymentAttemptHandler"/> instance.</returns>
        public CreateOrReusePaymentAttemptHandler CreateSut()
        {
            return new CreateOrReusePaymentAttemptHandler(
                ParkingSessionReadRepository,
                TariffSnapshotReadRepository,
                PaymentAttemptReplayReadRepository,
                PaymentAttemptDbRoutineGateway,
                PaymentAttemptCreationPolicy,
                ProviderHandoffFactory,
                EventPublisher,
                SystemClock,
                Metrics,
                NullLogger<CreateOrReusePaymentAttemptHandler>.Instance,
                FiscalAdmissionGate);
        }
    }

    private sealed class RecordingIntegrationEventPublisher : IIntegrationEventPublisher
    {
        public List<IntegrationEventEnvelope> Published { get; } = new();

        public Task PublishAsync(IntegrationEventEnvelope envelope, CancellationToken cancellationToken)
        {
            Published.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopAdmissionLease : IFiscalBusinessDateAdmissionLease
    {
        public Task EnsureSafeToCloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
