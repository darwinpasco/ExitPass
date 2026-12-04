using System.Reflection;
using ExitPass.CentralPms.Application.Abstractions.Persistence;
using ExitPass.CentralPms.Application.VendorParking;
using ExitPass.CentralPms.Domain.Sessions;
using ExitPass.CentralPms.Domain.Tariffs;
using ExitPass.CentralPms.Infrastructure.PaymentAttempts;
using ExitPass.CentralPms.Infrastructure.VendorParking;
using ExitPass.CentralPms.IntegrationTests.Shared;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace ExitPass.CentralPms.IntegrationTests.Persistence;

public sealed class VendorParkingResolutionPersistenceIntegrationTests
{
    [Fact]
    public void AuthoritativeQuoteComparison_WhenLiveAmountChanges_ReturnsFalse()
    {
        var existing = ComparisonTariff(70m, DateTimeOffset.UtcNow.AddMinutes(-1));
        var incoming = ComparisonTariff(100m, DateTimeOffset.UtcNow);

        InvokeQuoteComparison(existing, incoming).Should().BeFalse();
    }

    [Fact]
    public void AuthoritativeQuoteComparison_WhenOnlyCalculationWindowChanges_ReturnsTrue()
    {
        var existing = ComparisonTariff(70m, DateTimeOffset.UtcNow.AddMinutes(-1));
        var incoming = ComparisonTariff(70m, DateTimeOffset.UtcNow);

        InvokeQuoteComparison(existing, incoming).Should().BeTrue();
    }

    [Fact]
    public void AuthoritativeRefreshComparison_WhenOnlyStatutoryAdjustmentDiffers_ReturnsTrue()
    {
        var calculatedAt = DateTimeOffset.Parse("2026-10-20T14:52:53Z");
        var applied = AppliedComparisonTariff(500m, calculatedAt);
        var vendor = ComparisonTariff(500m, calculatedAt.AddMinutes(1), applied.ParkingSessionId, "1");

        InvokeRefreshQuoteComparison(applied, vendor).Should().BeTrue();
    }

    [Fact]
    public void AuthoritativeRefreshComparison_WhenVendorGrossChanges_ReturnsFalse()
    {
        var calculatedAt = DateTimeOffset.Parse("2026-10-20T14:52:53Z");
        var applied = AppliedComparisonTariff(500m, calculatedAt);
        var vendor = ComparisonTariff(530m, calculatedAt.AddMinutes(1), applied.ParkingSessionId, "1");

        InvokeRefreshQuoteComparison(applied, vendor).Should().BeFalse();
    }

    [Fact]
    public async Task PersistContinuityResolution_WhenQuoteIsStillActive_ReusesSessionAndSnapshot()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("REUSE", DateTimeOffset.UtcNow.AddMinutes(10));

        var first = await persistence.PersistAsync(fixture.Request, CancellationToken.None);
        var replaySessionId = Guid.NewGuid();
        var replay = await persistence.PersistAsync(
            Request(
                fixture,
                replaySessionId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.ExitPassContinuity),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.TariffSnapshotWasReused.Should().BeTrue();
        replay.ParkingSession.ParkingSessionId.Should().Be(first.ParkingSession.ParkingSessionId);
        replay.TariffSnapshot.TariffSnapshotId.Should().Be(first.TariffSnapshot.TariffSnapshotId);
    }

    [Fact]
    public async Task PersistContinuityResolution_WhenPreviousQuoteExpired_CreatesFreshImmutableSnapshot()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("EXPIRED", DateTimeOffset.UtcNow.AddMinutes(-1));

        var first = await persistence.PersistAsync(fixture.Request, CancellationToken.None);
        var freshTariffId = Guid.NewGuid();
        var replay = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                freshTariffId,
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.ExitPassContinuity),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.TariffSnapshotWasReused.Should().BeFalse();
        replay.ParkingSession.ParkingSessionId.Should().Be(first.ParkingSession.ParkingSessionId);
        replay.TariffSnapshot.TariffSnapshotId.Should().NotBe(first.TariffSnapshot.TariffSnapshotId);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenContinuityQuoteExists_ReplacesContinuityWithLiveTariff()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-RECOVERY", DateTimeOffset.UtcNow.AddMinutes(10));

        var continuity = await persistence.PersistAsync(fixture.Request, CancellationToken.None);
        var liveTariffId = Guid.NewGuid();
        var live = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                liveTariffId,
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "HIKCENTRAL-LIVE-V1"),
            CancellationToken.None);

        live.ParkingSessionWasReused.Should().BeTrue();
        live.TariffSnapshotWasReused.Should().BeFalse();
        live.ParkingSession.ParkingSessionId.Should().Be(continuity.ParkingSession.ParkingSessionId);
        live.TariffSnapshot.TariffSnapshotId.Should().NotBe(continuity.TariffSnapshot.TariffSnapshotId);
        live.TariffSnapshot.TariffVersionReference.Should().Be("HIKCENTRAL-LIVE-V1");
    }

    [Fact]
    public async Task PersistLiveResolution_WhenActiveQuoteAmountChanges_CreatesFreshImmutableSnapshot()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-AMOUNT-CHANGE", DateTimeOffset.UtcNow.AddMinutes(10));
        var first = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "HIKCENTRAL-LIVE-V1",
                amount: 70m),
            CancellationToken.None);

        var refreshed = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "HIKCENTRAL-LIVE-V1",
                amount: 100m),
            CancellationToken.None);

        refreshed.ParkingSessionWasReused.Should().BeTrue();
        refreshed.TariffSnapshotWasReused.Should().BeFalse();
        refreshed.TariffSnapshot.TariffSnapshotId.Should().NotBe(first.TariffSnapshot.TariffSnapshotId);
        refreshed.TariffSnapshot.GrossAmount.Should().Be(100m);
        refreshed.TariffSnapshot.NetPayable.Should().Be(100m);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenActiveQuoteIsUnchanged_ReusesSnapshot()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-UNCHANGED", DateTimeOffset.UtcNow.AddMinutes(10));
        var first = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "HIKCENTRAL-LIVE-V1",
                amount: 70m),
            CancellationToken.None);

        var replay = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "HIKCENTRAL-LIVE-V1",
                amount: 70m),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.TariffSnapshotWasReused.Should().BeTrue();
        replay.TariffSnapshot.TariffSnapshotId.Should().Be(first.TariffSnapshot.TariffSnapshotId);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenAppliedStatutoryBaseQuoteIsUnchanged_ReusesAppliedSnapshot()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-STATUTORY-UNCHANGED", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var appliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());

        var replay = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.TariffSnapshotWasReused.Should().BeTrue();
        replay.TariffSnapshot.TariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        replay.TariffSnapshot.GrossAmount.Should().Be(500m);
        replay.TariffSnapshot.StatutoryDiscountAmount.Should().Be(446.43m);
        replay.TariffSnapshot.NetPayable.Should().Be(0m);
        replay.EffectivePayableBasis.Should().NotBeNull();
        replay.EffectivePayableBasis!.AppliedTariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        replay.EffectivePayableBasis.FinalPayableAmountMinorUnits.Should().Be(0);
        (await CountAppliedStatutoryPayableBasesAsync(initial.ParkingSession.ParkingSessionId)).Should().Be(1);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenZeroPayableFiscalConfigurationRetryExists_ReusesOnlyUnchangedAppliedBasis()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture(
            "LIVE-STATUTORY-FISCAL-RETRY",
            DateTimeOffset.UtcNow.AddMinutes(10),
            plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var appliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());
        await InsertRecoverableZeroPayableFiscalConfigurationFailureAsync(
            initial.ParkingSession.ParkingSessionId,
            appliedTariffSnapshotId);
        await ExpireTariffWithoutChangingLifecycleStateAsync(appliedTariffSnapshotId);

        var replay = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.TariffSnapshotWasReused.Should().BeTrue();
        replay.TariffSnapshot.TariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        replay.TariffSnapshot.NetPayable.Should().Be(0m);
        replay.EffectivePayableBasis.Should().NotBeNull();
        replay.EffectivePayableBasis!.FinalPayableAmountMinorUnits.Should().Be(0);

        var changedQuote = () => persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);
        var exception = await changedQuote.Should().ThrowAsync<VendorParkingResolutionPersistenceException>();
        exception.Which.ErrorCode.Should().Be("EFFECTIVE_PAYABLE_BASIS_INVALID");

        var state = await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId);
        state.TotalTariffSnapshots.Should().Be(2);
        state.FiscalReferences.Should().Be(1);
        state.ExitAuthorizations.Should().Be(0);
        state.PaymentAttempts.Should().Be(0);
        state.RecalculationHistoryCount.Should().Be(0);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenAppliedStatutoryGrossIncreases_RecalculatesOneZeroPayableRevision()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-STATUTORY-CHANGED", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var originalAppliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());

        var refreshed = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 830m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        refreshed.ParkingSessionWasReused.Should().BeTrue();
        refreshed.TariffSnapshotWasReused.Should().BeFalse();
        refreshed.TariffSnapshot.TariffSnapshotId.Should().NotBe(originalAppliedTariffSnapshotId);
        refreshed.TariffSnapshot.GrossAmount.Should().Be(830m);
        refreshed.TariffSnapshot.StatutoryDiscountAmount.Should().Be(741.07m);
        refreshed.TariffSnapshot.NetPayable.Should().Be(0m);
        refreshed.EffectivePayableBasis.Should().NotBeNull();
        refreshed.EffectivePayableBasis!.AppliedTariffSnapshotId.Should().Be(refreshed.TariffSnapshot.TariffSnapshotId);
        refreshed.EffectivePayableBasis.StatutoryDiscountAmountMinorUnits.Should().Be(74107);
        refreshed.EffectivePayableBasis.FinalPayableAmountMinorUnits.Should().Be(0);

        var paymentBasisRepository = new TariffSnapshotReadRepository(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:MainDatabase"] =
                        CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString()
                })
                .Build());
        var channelReadback = await paymentBasisRepository.GetEffectiveAppliedTariffSnapshotAsync(
            initial.ParkingSession.ParkingSessionId,
            CancellationToken.None);
        channelReadback.Should().NotBeNull();
        channelReadback!.AppliedTariffSnapshotId.Should().Be(refreshed.TariffSnapshot.TariffSnapshotId);
        channelReadback.StatutoryDiscountAmountMinorUnits.Should().Be(74107);
        channelReadback.FinalPayableAmountMinorUnits.Should().Be(0);

        var replay = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 830m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        replay.TariffSnapshotWasReused.Should().BeTrue();
        replay.TariffSnapshot.TariffSnapshotId.Should().Be(refreshed.TariffSnapshot.TariffSnapshotId);
        (await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId)).Should().BeEquivalentTo(
            new AppliedStatutoryRevisionState(
                TotalTariffSnapshots: 4,
                ActiveTariffSnapshots: 1,
                StatutoryAdjustedSnapshots: 2,
                PayableBasisApplications: 1,
                DecisionCommands: 1,
                PaymentAttempts: 0,
                FiscalReferences: 0,
                ExitAuthorizations: 0,
                OriginalApplicationGrossMinorUnits: 50000,
                CurrentGrossMinorUnits: 83000,
                CurrentVatMinorUnits: 8893,
                CurrentStatutoryDiscountMinorUnits: 74107,
                CurrentPayableMinorUnits: 0,
                RecalculationHistoryCount: 1));
        await AssertRecalculationEvidenceIsImmutableAsync(initial.ParkingSession.ParkingSessionId);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenAppliedStatutoryTariffVersionChanges_RecalculatesAndPreservesDecision()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-STATUTORY-VERSION", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var originalAppliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());

        var refreshed = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "2",
                amount: 500m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        refreshed.TariffSnapshotWasReused.Should().BeFalse();
        refreshed.TariffSnapshot.TariffSnapshotId.Should().NotBe(originalAppliedTariffSnapshotId);
        refreshed.TariffSnapshot.TariffVersionReference.Should().Be("2|STATUTORY_DISCOUNT_APPLIED");
        refreshed.TariffSnapshot.NetPayable.Should().Be(0m);
        (await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId)).Should().Match<AppliedStatutoryRevisionState>(
            state => state.StatutoryAdjustedSnapshots == 2 &&
                     state.PayableBasisApplications == 1 &&
                     state.DecisionCommands == 1 &&
                     state.CurrentPayableMinorUnits == 0);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenConcurrentChannelsObserveChangedStatutoryFee_CreatesOneRevision()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-STATUTORY-CONCURRENT", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());

        var webPayResolution = persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);
        var aptResolution = persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        var results = await Task.WhenAll(webPayResolution, aptResolution);

        results.Select(result => result.ParkingSession.ParkingSessionId)
            .Should().OnlyContain(sessionId => sessionId == initial.ParkingSession.ParkingSessionId);
        results.Select(result => result.TariffSnapshot.TariffSnapshotId).Distinct().Should().ContainSingle();
        results.Should().ContainSingle(result => !result.TariffSnapshotWasReused);
        results.Should().ContainSingle(result => result.TariffSnapshotWasReused);
        foreach (var result in results)
        {
            result.TariffSnapshot.GrossAmount.Should().Be(530m);
            result.TariffSnapshot.StatutoryDiscountAmount.Should().Be(473.21m);
            result.TariffSnapshot.NetPayable.Should().Be(0m);
            result.EffectivePayableBasis.Should().NotBeNull();
            result.EffectivePayableBasis!.FinalPayableAmountMinorUnits.Should().Be(0);
        }

        var state = await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId);
        state.TotalTariffSnapshots.Should().Be(4);
        state.ActiveTariffSnapshots.Should().Be(1);
        state.StatutoryAdjustedSnapshots.Should().Be(2);
        state.PayableBasisApplications.Should().Be(1);
        state.DecisionCommands.Should().Be(1);
        state.RecalculationHistoryCount.Should().Be(1);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenConsumedStatutoryBasisHasOnlyFinalizedFailedAttempt_CreatesFreshRevisionAndPreservesHistory()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-STATUTORY-FAILED-ONLY", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var originalAppliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());
        var paymentAttemptId = await InsertPaymentAttemptAsync(
            initial.ParkingSession.ParkingSessionId,
            originalAppliedTariffSnapshotId,
            "FAILED",
            isFinalized: true);
        var originalAttempt = await ReadPaymentAttemptHistoryAsync(paymentAttemptId);
        var originalConsumedAt = await ReadTariffConsumedAtAsync(originalAppliedTariffSnapshotId);

        var refreshed = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        refreshed.TariffSnapshotWasReused.Should().BeFalse();
        refreshed.TariffSnapshot.TariffSnapshotId.Should().NotBe(originalAppliedTariffSnapshotId);
        refreshed.TariffSnapshot.GrossAmount.Should().Be(530m);
        refreshed.TariffSnapshot.NetPayable.Should().Be(0m);
        refreshed.EffectivePayableBasis.Should().NotBeNull();
        refreshed.EffectivePayableBasis!.EffectiveTariffSnapshotId.Should().Be(refreshed.TariffSnapshot.TariffSnapshotId);
        refreshed.EffectivePayableBasis.AppliedTariffSnapshotId.Should().Be(refreshed.TariffSnapshot.TariffSnapshotId);
        refreshed.EffectivePayableBasis.EffectiveTariffSnapshotId.Should().NotBe(originalAppliedTariffSnapshotId);
        (await ReadPaymentAttemptHistoryAsync(paymentAttemptId)).Should().Be(originalAttempt);
        (await ReadTariffConsumedAtAsync(originalAppliedTariffSnapshotId)).Should().Be(originalConsumedAt);

        var state = await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId);
        state.TotalTariffSnapshots.Should().Be(4);
        state.ActiveTariffSnapshots.Should().Be(1);
        state.StatutoryAdjustedSnapshots.Should().Be(2);
        state.PaymentAttempts.Should().Be(1);
        state.CurrentGrossMinorUnits.Should().Be(53000);
        state.CurrentPayableMinorUnits.Should().Be(0);
        state.RecalculationHistoryCount.Should().Be(1);
        await AssertPriorConsumedTariffWasSupersededAsync(originalAppliedTariffSnapshotId);
        await AssertRecalculationEvidenceIsImmutableAsync(initial.ParkingSession.ParkingSessionId);
    }

    [Theory]
    [InlineData("REQUESTED", false)]
    [InlineData("PENDING_PROVIDER", false)]
    [InlineData("PENDING_FINALIZATION", false)]
    [InlineData("CONFIRMED", true)]
    public async Task PersistLiveResolution_WhenConsumedStatutoryBasisHasActiveOrConfirmedAttempt_ReusesFrozenBasis(
        string attemptStatus,
        bool isFinalized)
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture(
            $"LIVE-STATUTORY-FROZEN-{attemptStatus}",
            DateTimeOffset.UtcNow.AddMinutes(10),
            plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var appliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());
        var expectedLineage = await ReadStatutoryLineageAsync(appliedTariffSnapshotId);
        await InsertPaymentAttemptAsync(
            initial.ParkingSession.ParkingSessionId,
            appliedTariffSnapshotId,
            attemptStatus,
            isFinalized);

        var result = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        result.TariffSnapshotWasReused.Should().BeTrue();
        result.TariffSnapshot.TariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        result.TariffSnapshot.GrossAmount.Should().Be(500m);
        result.TariffSnapshot.NetPayable.Should().Be(0m);
        result.EffectivePayableBasis.Should().NotBeNull();
        result.EffectivePayableBasis!.StatutoryDiscountApplied.Should().BeTrue();
        result.EffectivePayableBasis.StatutoryDiscountValidationId.Should().Be(expectedLineage.ValidationId);
        result.EffectivePayableBasis.StatutoryDiscountApplicationId.Should().Be(expectedLineage.ApplicationId);
        result.EffectivePayableBasis.StatutoryDiscountDecisionCommandId.Should().Be(expectedLineage.DecisionCommandId);
        result.EffectivePayableBasis.OriginalTariffSnapshotId.Should().Be(expectedLineage.OriginalTariffSnapshotId);
        result.EffectivePayableBasis.EffectiveTariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        result.EffectivePayableBasis.AppliedTariffSnapshotId.Should().Be(appliedTariffSnapshotId);
        result.EffectivePayableBasis.PolicyResolutionBasis.Should().Be("LOCAL_ORDINANCE_APPLIED");
        result.EffectivePayableBasis.AppliedPolicyReferenceId.Should().Be(expectedLineage.AppliedPolicyReferenceId);
        result.EffectivePayableBasis.BenefitType.Should().Be("STATUTORY_DISCOUNT_VAT_EXEMPT");
        result.EffectivePayableBasis.EntitlementType.Should().Be("SENIOR_CITIZEN");
        result.EffectivePayableBasis.StatutoryDiscountAmountMinorUnits.Should().Be(44643);
        result.EffectivePayableBasis.FinalPayableAmountMinorUnits.Should().Be(0);
        result.EffectivePayableBasis.StatutoryDiscountDecisionTimestamp.Should().Be(expectedLineage.DecisionTimestamp);
        var state = await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId);
        state.TotalTariffSnapshots.Should().Be(2);
        state.ActiveTariffSnapshots.Should().Be(0);
        state.PaymentAttempts.Should().Be(1);
        state.CurrentGrossMinorUnits.Should().Be(50000);
        state.RecalculationHistoryCount.Should().Be(0);
    }

    [Theory]
    [InlineData("EXPIRED", true)]
    [InlineData("CANCELLED", true)]
    [InlineData("FAILED", false)]
    public async Task PersistLiveResolution_WhenConsumedStatutoryBasisIsNotFinalizedFailedOnly_RejectsReplacement(
        string attemptStatus,
        bool isFinalized)
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture(
            $"LIVE-STATUTORY-PAYMENT-{attemptStatus}",
            DateTimeOffset.UtcNow.AddMinutes(10),
            plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var appliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());
        await InsertPaymentAttemptAsync(
            initial.ParkingSession.ParkingSessionId,
            appliedTariffSnapshotId,
            attemptStatus,
            isFinalized);

        Func<Task> action = () => persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<VendorParkingResolutionPersistenceException>();
        exception.Which.ErrorCode.Should().Be("EFFECTIVE_PAYABLE_BASIS_INVALID");

        var state = await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId);
        state.TotalTariffSnapshots.Should().Be(2);
        state.ActiveTariffSnapshots.Should().Be(0);
        state.StatutoryAdjustedSnapshots.Should().Be(1);
        state.PaymentAttempts.Should().Be(1);
        state.CurrentGrossMinorUnits.Should().Be(50000);
        state.CurrentPayableMinorUnits.Should().Be(0);
        state.RecalculationHistoryCount.Should().Be(0);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenFailedAttemptHasPaymentAndExitFinality_RejectsReplacement()
    {
        var persistence = CreatePersistence();
        var fixture = CreateFixture("LIVE-STATUTORY-FAILED-FINALITY", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true);
        var initial = await persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 500m),
            CancellationToken.None);
        var appliedTariffSnapshotId = await InsertAppliedStatutoryPayableBasisAsync(
            initial.ParkingSession.ParkingSessionId,
            initial.TariffSnapshot.TariffSnapshotId,
            Guid.NewGuid());
        var paymentAttemptId = await InsertPaymentAttemptAsync(
            initial.ParkingSession.ParkingSessionId,
            appliedTariffSnapshotId,
            "FAILED",
            isFinalized: true);
        await InsertPaymentAndExitFinalityAsync(initial.ParkingSession.ParkingSessionId, paymentAttemptId);

        Func<Task> action = () => persistence.PersistAsync(
            Request(
                fixture,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                tariffVersionReference: "1",
                amount: 530m,
                referencesAlreadyExist: true),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<VendorParkingResolutionPersistenceException>();
        exception.Which.ErrorCode.Should().Be("EFFECTIVE_PAYABLE_BASIS_INVALID");
        var state = await ReadAppliedStatutoryRevisionStateAsync(initial.ParkingSession.ParkingSessionId);
        state.TotalTariffSnapshots.Should().Be(2);
        state.PaymentAttempts.Should().Be(1);
        state.ExitAuthorizations.Should().Be(1);
        state.RecalculationHistoryCount.Should().Be(0);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenPlateOnlyProjectionMatchesEntry_ReusesCanonicalProjectedSession()
    {
        var persistence = CreatePersistence();
        var entryTime = DateTimeOffset.Parse("2026-10-20T19:19:57+08:00");
        var fixture = CreateFixture("PLATE-PROJECTION", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true, entryTime: entryTime);
        var projectedReference = $"record-{Guid.NewGuid():N}";
        fixture = fixture with { VendorSessionReference = projectedReference };

        var canonical = await persistence.PersistAsync(
            Request(fixture, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10), VendorParkingTariffOrigin.LiveVendor),
            CancellationToken.None);
        await InsertProjectionAsync(fixture, projectedReference, entryTime);

        var calculated = fixture with
        {
            VendorSessionReference = $"HIKCENTRAL:{fixture.PlateNumber}:{entryTime:yyyyMMddHHmmss}"
        };
        var replay = await persistence.PersistAsync(
            Request(
                calculated,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                referencesAlreadyExist: true),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.ParkingSession.ParkingSessionId.Should().Be(canonical.ParkingSession.ParkingSessionId);
        replay.ParkingSession.VendorSessionRef.Should().Be(projectedReference);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenTicketedProjectionMatchesEntry_ReusesCanonicalProjectedSession()
    {
        var persistence = CreatePersistence();
        var entryTime = DateTimeOffset.Parse("2026-10-20T20:19:57+08:00");
        var fixture = CreateFixture("TICKET-PROJECTION", DateTimeOffset.UtcNow.AddMinutes(10), entryTime: entryTime);
        var projectedReference = $"record-{Guid.NewGuid():N}";
        fixture = fixture with { VendorSessionReference = projectedReference };

        var canonical = await persistence.PersistAsync(
            Request(fixture, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10), VendorParkingTariffOrigin.LiveVendor),
            CancellationToken.None);
        await InsertProjectionAsync(fixture, projectedReference, entryTime);

        var calculated = fixture with
        {
            VendorSessionReference = $"HIKCENTRAL:{fixture.TicketReference}:{entryTime:yyyyMMddHHmmss}"
        };
        var replay = await persistence.PersistAsync(
            Request(
                calculated,
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                referencesAlreadyExist: true),
            CancellationToken.None);

        replay.ParkingSessionWasReused.Should().BeTrue();
        replay.ParkingSession.ParkingSessionId.Should().Be(canonical.ParkingSession.ParkingSessionId);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenProjectionIdentityIsAmbiguous_RejectsInsteadOfMatchingByPlate()
    {
        var persistence = CreatePersistence();
        var entryTime = DateTimeOffset.Parse("2026-10-20T21:19:57+08:00");
        var fixture = CreateFixture("AMBIGUOUS-PROJECTION", DateTimeOffset.UtcNow.AddMinutes(10), plateOnly: true, entryTime: entryTime);

        await persistence.PersistAsync(
            Request(fixture, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10), VendorParkingTariffOrigin.LiveVendor),
            CancellationToken.None);
        await InsertProjectionAsync(fixture, $"record-{Guid.NewGuid():N}", entryTime);
        await InsertProjectionAsync(fixture, $"record-{Guid.NewGuid():N}", entryTime);

        var action = () => persistence.PersistAsync(
            Request(
                fixture with { VendorSessionReference = $"HIKCENTRAL:{fixture.PlateNumber}:{entryTime:yyyyMMddHHmmss}" },
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                referencesAlreadyExist: true),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<VendorParkingResolutionPersistenceException>();
        exception.Which.ErrorCode.Should().Be("VENDOR_PARKING_PROJECTION_IDENTITY_AMBIGUOUS");
    }

    [Fact]
    public async Task PersistLiveResolution_WhenPlateMatchesDifferentEntry_DoesNotReuseHistoricalSession()
    {
        var persistence = CreatePersistence();
        var currentEntry = DateTimeOffset.Parse("2026-10-20T22:19:57+08:00");
        var fixture = CreateFixture(
            "HISTORICAL-PLATE",
            DateTimeOffset.UtcNow.AddMinutes(10),
            plateOnly: true,
            entryTime: currentEntry);
        var historicalReference = $"record-{Guid.NewGuid():N}";
        var historical = fixture with
        {
            EntryTime = currentEntry.AddDays(-1),
            VendorSessionReference = historicalReference
        };

        var historicalResult = await persistence.PersistAsync(
            Request(historical, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10), VendorParkingTariffOrigin.LiveVendor),
            CancellationToken.None);
        await InsertProjectionAsync(historical, historicalReference, historical.EntryTime);

        var syntheticReference = $"HIKCENTRAL:{fixture.PlateNumber}:{currentEntry:yyyyMMddHHmmss}";
        var current = await persistence.PersistAsync(
            Request(
                fixture with { VendorSessionReference = syntheticReference },
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor,
                referencesAlreadyExist: true),
            CancellationToken.None);

        current.ParkingSessionWasReused.Should().BeFalse();
        current.ParkingSession.ParkingSessionId.Should().NotBe(historicalResult.ParkingSession.ParkingSessionId);
        current.ParkingSession.VendorSessionRef.Should().Be(syntheticReference);
    }

    [Fact]
    public async Task PersistLiveResolution_WhenPlateAndEntryMatchDifferentSite_DoesNotReuseForeignSession()
    {
        var persistence = CreatePersistence();
        var entryTime = DateTimeOffset.Parse("2026-10-20T23:19:57+08:00");
        var local = CreateFixture(
            "LOCAL-SITE",
            DateTimeOffset.UtcNow.AddMinutes(10),
            plateOnly: true,
            entryTime: entryTime);
        var foreignReference = $"record-{Guid.NewGuid():N}";
        var foreign = CreateFixture(
            "FOREIGN-SITE",
            DateTimeOffset.UtcNow.AddMinutes(10),
            plateOnly: true,
            entryTime: entryTime) with
        {
            PlateNumber = local.PlateNumber,
            VendorSessionReference = foreignReference
        };

        var foreignResult = await persistence.PersistAsync(
            Request(foreign, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10), VendorParkingTariffOrigin.LiveVendor),
            CancellationToken.None);
        await InsertProjectionAsync(foreign, foreignReference, entryTime);

        var syntheticReference = $"HIKCENTRAL:{local.PlateNumber}:{entryTime:yyyyMMddHHmmss}";
        var localResult = await persistence.PersistAsync(
            Request(
                local with { VendorSessionReference = syntheticReference },
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(10),
                VendorParkingTariffOrigin.LiveVendor),
            CancellationToken.None);

        localResult.ParkingSessionWasReused.Should().BeFalse();
        localResult.ParkingSession.ParkingSessionId.Should().NotBe(foreignResult.ParkingSession.ParkingSessionId);
        localResult.ParkingSession.VendorSessionRef.Should().Be(syntheticReference);
    }

    private static VendorParkingResolutionPersistence CreatePersistence() =>
        new(CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());

    private static Fixture CreateFixture(
        string suffix,
        DateTimeOffset expiresAt,
        bool plateOnly = false,
        DateTimeOffset? entryTime = null)
    {
        var siteGroupId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var parkingSessionId = Guid.NewGuid();
        var fixture = new Fixture(
            siteGroupId,
            siteId,
            plateOnly ? null : $"CONT-{suffix}-{Guid.NewGuid():N}",
            $"PLATE-{Guid.NewGuid():N}"[..16],
            $"VENDOR-{suffix}-{Guid.NewGuid():N}",
            $"EXITPASS-CONTINUITY:SYNTHETIC-{suffix}-V1",
            entryTime ?? DateTimeOffset.UtcNow.AddHours(-2));

        return fixture with
        {
            Request = Request(
                fixture,
                parkingSessionId,
                Guid.NewGuid(),
                expiresAt,
                VendorParkingTariffOrigin.ExitPassContinuity)
        };
    }

    private static PersistVendorParkingResolutionRequest Request(
        Fixture fixture,
        Guid parkingSessionId,
        Guid tariffSnapshotId,
        DateTimeOffset expiresAt,
        VendorParkingTariffOrigin tariffOrigin,
        string? tariffVersionReference = null,
        decimal amount = 100m,
        bool referencesAlreadyExist = false) =>
        new()
        {
            ParkingSession = Session(fixture, parkingSessionId),
            TariffSnapshot = Tariff(
                fixture,
                tariffSnapshotId,
                parkingSessionId,
                expiresAt,
                tariffVersionReference,
                amount),
            TariffOrigin = tariffOrigin,
            ReferencesAlreadyExist = referencesAlreadyExist,
            CorrelationId = Guid.NewGuid()
        };

    private static ParkingSession Session(Fixture fixture, Guid parkingSessionId) =>
        ParkingSession.Rehydrate(
            parkingSessionId,
            fixture.SiteGroupId.ToString("D"),
            fixture.SiteId.ToString("D"),
            fixture.VendorSystemCode,
            fixture.VendorSessionReference,
            fixture.TicketReference is null ? "PLATE" : "TICKET",
            fixture.PlateNumber,
            fixture.TicketReference,
            fixture.EntryTime,
            ParkingSessionStatus.PaymentRequired);

    private static async Task InsertProjectionAsync(
        Fixture fixture,
        string vendorRecordGuid,
        DateTimeOffset entryTime)
    {
        await using var connection = new NpgsqlConnection(CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO sessions.vendor_session_projections (
                vendor_session_projection_id, vendor_system_id, site_id, site_group_id,
                parking_lot_index_code, vendor_record_guid, card_num, plate_license,
                enter_time, source_api, source_payload_hash, source_event_at,
                stable_identity_type, stable_identity_key, first_seen_at, last_seen_at,
                last_refreshed_at, projection_status, correlation_id, created_by_service_identity_id)
            SELECT
                gen_random_uuid(), vendor.vendor_system_id, @site_id, @site_group_id,
                '1', @vendor_record_guid, @card_num, @plate_number,
                @entry_time, 'integration-test', repeat('a', 64), @entry_time,
                'VENDOR_RECORD_GUID', @stable_identity_key, now(), now(),
                now(), 'ACTIVE', gen_random_uuid(), '12000000-0000-0000-0000-000000000001'
            FROM integration.vendor_systems AS vendor
            WHERE vendor.vendor_code = @vendor_system_code
              AND vendor.environment_code = 'TEST';
            """,
            connection);
        command.Parameters.Add("site_id", NpgsqlDbType.Uuid).Value = fixture.SiteId;
        command.Parameters.Add("site_group_id", NpgsqlDbType.Uuid).Value = fixture.SiteGroupId;
        command.Parameters.AddWithValue("vendor_record_guid", vendorRecordGuid);
        command.Parameters.Add("card_num", NpgsqlDbType.Text).Value = (object?)fixture.TicketReference ?? DBNull.Value;
        command.Parameters.AddWithValue("plate_number", fixture.PlateNumber);
        command.Parameters.Add("entry_time", NpgsqlDbType.TimestampTz).Value = entryTime.ToUniversalTime();
        command.Parameters.AddWithValue("stable_identity_key", $"stable-{Guid.NewGuid():N}");
        command.Parameters.AddWithValue("vendor_system_code", fixture.VendorSystemCode);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task<Guid> InsertAppliedStatutoryPayableBasisAsync(
        Guid parkingSessionId,
        Guid originalTariffSnapshotId,
        Guid correlationId)
    {
        var validationId = Guid.NewGuid();
        var applicationId = Guid.NewGuid();
        var decisionCommandId = Guid.NewGuid();
        var appliedTariffSnapshotId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            UPDATE core.tariff_snapshots
            SET snapshot_status = 'SUPERSEDED'::core.tariff_snapshot_status_enum,
                superseded_by_tariff_snapshot_id = @applied_tariff_snapshot_id,
                updated_at = NOW(),
                row_version = row_version + 1
            WHERE tariff_snapshot_id = @original_tariff_snapshot_id;

            INSERT INTO discounts.statutory_discount_validations (
                statutory_discount_validation_id, parking_session_id, tariff_snapshot_id,
                entitlement_type, policy_resolution_basis, local_ordinance_applied,
                national_law_fallback_applied, validation_channel, validation_status,
                currency_code, gross_amount_at_validation, statutory_discount_amount,
                net_amount_after_discount, evidence_required, evidence_captured,
                requested_at, validated_at, correlation_id, created_at,
                created_by_service_identity_id, updated_at, updated_by_service_identity_id, row_version)
            VALUES (
                @validation_id, @parking_session_id, @original_tariff_snapshot_id,
                'SENIOR_CITIZEN', 'LOCAL_ORDINANCE_APPLIED', TRUE,
                FALSE, 'OPERATOR_ASSISTED', 'APPROVED',
                'PHP', 500, 446.43,
                0, FALSE, TRUE,
                NOW(), NOW(), @correlation_id, NOW(),
                @service_identity_id, NOW(), @service_identity_id, 1);

            INSERT INTO core.tariff_snapshots (
                tariff_snapshot_id, parking_session_id, vendor_system_id, vendor_tariff_ref,
                tariff_version_reference, currency_code, gross_amount,
                statutory_discount_amount, coupon_discount_amount, net_amount,
                statutory_discount_validation_id, coupon_application_id, snapshot_status,
                calculated_at, expires_at, consumed_at, correlation_id, created_at,
                created_by_service_identity_id, updated_at, updated_by_service_identity_id, row_version)
            SELECT
                @applied_tariff_snapshot_id, ts.parking_session_id, ts.vendor_system_id, ts.vendor_tariff_ref,
                COALESCE(ts.tariff_version_reference, 'TEST') || '|STATUTORY_DISCOUNT_APPLIED',
                ts.currency_code, 500,
                446.43, 0, 0,
                @validation_id, NULL, 'ACTIVE',
                NOW(), ts.expires_at, NULL, @correlation_id, NOW(),
                ts.created_by_service_identity_id, NOW(), ts.updated_by_service_identity_id, 1
            FROM core.tariff_snapshots AS ts
            WHERE ts.tariff_snapshot_id = @original_tariff_snapshot_id;

            INSERT INTO discounts.statutory_discount_payable_basis_applications (
                statutory_discount_payable_basis_application_id, statutory_discount_validation_id,
                parking_session_id, original_tariff_snapshot_id, applied_tariff_snapshot_id,
                application_status, application_channel, gross_amount_minor_units,
                vat_amount_minor_units, vat_exclusive_amount_minor_units,
                statutory_discount_amount_minor_units, final_payable_amount_minor_units,
                currency_code, computation_basis_json, rounding_mode, applied_at,
                applied_by_service_identity_id, idempotency_key, correlation_id, created_at,
                created_by_service_identity_id, updated_at, updated_by_service_identity_id, row_version)
            VALUES (
                @application_id, @validation_id,
                @parking_session_id, @original_tariff_snapshot_id, @applied_tariff_snapshot_id,
                'APPLIED'::discounts.statutory_discount_payable_application_status_enum,
                'SYSTEM'::discounts.statutory_discount_payable_application_channel_enum,
                50000, 5357, 44643,
                44643, 0,
                'PHP', jsonb_build_object(
                    'policyContext', jsonb_build_object(
                        'policyResolutionBasis', 'LOCAL_ORDINANCE_APPLIED',
                        'benefitType', 'STATUTORY_DISCOUNT')),
                'HALF_AWAY_FROM_ZERO', NOW(),
                @service_identity_id, 'vendor-parking-statutory-replay-' || @application_id::text,
                @correlation_id, NOW(),
                @service_identity_id, NOW(), @service_identity_id, 1);

            INSERT INTO discounts.statutory_discount_decision_commands (
                statutory_discount_decision_command_id, request_reference, parking_session_id,
                source_channel, entitlement_type, business_identity, idempotency_scope,
                idempotency_key, semantic_request_hash, semantic_hash_source_version,
                statutory_discount_validation_id, payable_basis_application_id,
                original_tariff_snapshot_id, applied_tariff_snapshot_id,
                decision_status, command_status, decision_result_status,
                result_classification, retryable, recovery_classification,
                policy_resolution_basis, local_ordinance_applied,
                gross_amount_minor_units, vat_exclusive_amount_minor_units,
                vat_amount_minor_units, statutory_discount_amount_minor_units,
                net_payable_amount_minor_units, currency_code,
                evidence_required, evidence_recorded, reason_code,
                original_correlation_id, created_at, processing_started_at,
                decided_at, applied_at, completed_at, updated_at)
            VALUES (
                @decision_command_id, gen_random_uuid(), @parking_session_id,
                'OPERATOR_CONSOLE', 'SENIOR_CITIZEN',
                'vendor-parking-statutory-replay-' || @decision_command_id::text,
                'vendor-parking-statutory-replay', @decision_command_id::text,
                'sha256:' || repeat('0', 64), 'statutory-discount-decision:sha256:v2',
                @validation_id, @application_id,
                @original_tariff_snapshot_id, @applied_tariff_snapshot_id,
                'APPLIED_PAYABLE_BASIS', 'COMPLETED', 'APPROVED',
                'ACCEPTED', FALSE, 'NONE',
                'LOCAL_ORDINANCE_APPLIED', TRUE,
                50000, 44643, 5357, 44643, 0, 'PHP',
                FALSE, TRUE, 'APPROVED_FULL_PARKING_BENEFIT',
                @correlation_id, NOW(), NOW(), NOW(), NOW(), NOW(), NOW());

            INSERT INTO discounts.statutory_discount_payable_basis_application_commands (
                statutory_discount_payable_basis_application_command_id,
                request_reference, statutory_discount_decision_command_id,
                parking_session_id, site_id, entitlement_type, business_identity,
                idempotency_scope, idempotency_key, semantic_request_hash,
                semantic_hash_source_version, command_status, result_classification,
                retryable, recovery_classification,
                statutory_discount_validation_id,
                statutory_discount_payable_basis_application_id,
                original_tariff_snapshot_id, target_tariff_snapshot_id,
                applied_tariff_snapshot_id, applied_policy_reference_id,
                policy_resolution_basis, approved_discount_amount_minor_units,
                approved_vat_exclusive_amount_minor_units,
                approved_vat_amount_minor_units,
                approved_final_payable_amount_minor_units, currency_code,
                source_channel, original_correlation_id, created_at,
                processing_started_at, applied_at, completed_at, updated_at)
            SELECT
                gen_random_uuid(), gen_random_uuid(), @decision_command_id,
                @parking_session_id, parking.site_id, 'SENIOR_CITIZEN',
                'vendor-parking-statutory-application-' || @decision_command_id::text,
                'vendor-parking-statutory-application', @decision_command_id::text,
                'sha256:' || repeat('1', 64),
                'statutory-discount-payable-basis-application:sha256:v1',
                'APPLIED', 'APPLIED', FALSE, 'NONE',
                @validation_id, @application_id,
                @original_tariff_snapshot_id, NULL,
                @applied_tariff_snapshot_id, NULL,
                'LOCAL_ORDINANCE_APPLIED', 44643, 44643, 5357, 0, 'PHP',
                'OPERATOR_CONSOLE', @correlation_id, NOW(), NOW(), NOW(), NOW(), NOW()
            FROM core.parking_sessions AS parking
            WHERE parking.parking_session_id = @parking_session_id;
            """,
            connection);
        command.Parameters.AddWithValue("validation_id", validationId);
        command.Parameters.AddWithValue("application_id", applicationId);
        command.Parameters.AddWithValue("decision_command_id", decisionCommandId);
        command.Parameters.AddWithValue("applied_tariff_snapshot_id", appliedTariffSnapshotId);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        command.Parameters.AddWithValue("original_tariff_snapshot_id", originalTariffSnapshotId);
        command.Parameters.AddWithValue("correlation_id", correlationId);
        command.Parameters.AddWithValue("service_identity_id", Guid.Parse("12000000-0000-0000-0000-000000000001"));
        await command.ExecuteNonQueryAsync();
        return appliedTariffSnapshotId;
    }

    private static async Task<StatutoryLineageState> ReadStatutoryLineageAsync(Guid appliedTariffSnapshotId)
    {
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT
                application.statutory_discount_validation_id,
                application.statutory_discount_payable_basis_application_id,
                decision.statutory_discount_decision_command_id,
                application.original_tariff_snapshot_id,
                decision.applied_policy_reference_id,
                COALESCE(decision.decided_at, decision.applied_at, decision.created_at)
            FROM discounts.statutory_discount_payable_basis_applications AS application
            INNER JOIN discounts.statutory_discount_decision_commands AS decision
              ON decision.payable_basis_application_id =
                 application.statutory_discount_payable_basis_application_id
             AND decision.statutory_discount_validation_id = application.statutory_discount_validation_id
            WHERE application.applied_tariff_snapshot_id = @applied_tariff_snapshot_id;
            """,
            connection);
        command.Parameters.Add("applied_tariff_snapshot_id", NpgsqlDbType.Uuid).Value = appliedTariffSnapshotId;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return new StatutoryLineageState(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.GetFieldValue<DateTimeOffset>(5));
    }

    private static async Task<long> CountAppliedStatutoryPayableBasesAsync(Guid parkingSessionId)
    {
        await using var connection = new NpgsqlConnection(CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT COUNT(*)
            FROM discounts.statutory_discount_payable_basis_applications
            WHERE parking_session_id = @parking_session_id
              AND application_status = 'APPLIED'::discounts.statutory_discount_payable_application_status_enum;
            """,
            connection);
        command.Parameters.AddWithValue("parking_session_id", parkingSessionId);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task InsertRecoverableZeroPayableFiscalConfigurationFailureAsync(
        Guid parkingSessionId,
        Guid appliedTariffSnapshotId)
    {
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        var policyReferenceId = Guid.NewGuid();
        await using (var policyCommand = new NpgsqlCommand(
            """
            INSERT INTO discounts.discount_policy_references (
                discount_policy_reference_id,
                policy_code,
                policy_name,
                policy_description,
                policy_type,
                policy_level,
                entitlement_type,
                national_law_reference,
                jurisdiction_name,
                precedence_rank,
                policy_version,
                requires_operator_validation,
                requires_evidence_capture,
                policy_status,
                effective_from,
                created_by_service_identity_id,
                updated_by_service_identity_id)
            VALUES (
                @policy_reference_id,
                @policy_code,
                'Vendor parking fiscal retry test policy',
                'Test-owned policy reference for zero-payable fiscal retry ancestry.',
                'LEGAL_REFERENCE',
                'NATIONAL_LAW',
                'SENIOR_CITIZEN',
                'PH-STATUTORY-FISCAL-RETRY-TEST',
                'Philippines',
                100,
                'vpfr-test-v1',
                TRUE,
                TRUE,
                'ACTIVE',
                NOW() - INTERVAL '1 day',
                @service_identity_id,
                @service_identity_id);
            """,
            connection))
        {
            policyCommand.Parameters.Add("policy_reference_id", NpgsqlDbType.Uuid).Value = policyReferenceId;
            policyCommand.Parameters.Add("policy_code", NpgsqlDbType.Varchar).Value =
                $"VPFR_{policyReferenceId:N}"[..29];
            policyCommand.Parameters.Add("service_identity_id", NpgsqlDbType.Uuid).Value =
                Guid.Parse("12000000-0000-0000-0000-000000000001");
            (await policyCommand.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO core.fiscal_issuance_references (
                fiscal_issuance_reference_id,
                completion_basis,
                completion_authority_reference_id,
                statutory_discount_decision_command_id,
                statutory_discount_payable_basis_application_command_id,
                statutory_discount_validation_id,
                applied_policy_reference_id,
                parking_session_id,
                tariff_snapshot_id,
                site_id,
                payable_basis_ref,
                upstream_finality_reference,
                fiscal_number_assignment_state,
                fiscal_issuance_state,
                latest_exception_reason,
                latest_error_code,
                latest_error_posture,
                correlation_id,
                first_recorded_at,
                last_updated_at,
                is_active,
                is_superseded,
                is_reconciled)
            SELECT
                gen_random_uuid(),
                'ZERO_PAYABLE_STATUTORY_FINALITY',
                application.statutory_discount_payable_basis_application_command_id,
                application.statutory_discount_decision_command_id,
                application.statutory_discount_payable_basis_application_command_id,
                application.statutory_discount_validation_id,
                @policy_reference_id,
                application.parking_session_id,
                application.applied_tariff_snapshot_id,
                application.site_id,
                application.applied_tariff_snapshot_id::text,
                'ZERO_PAYABLE_STATUTORY_FINALITY:' ||
                    application.statutory_discount_payable_basis_application_command_id::text,
                'NOT_ASSIGNED',
                'FISCAL_ISSUANCE_FAILED_CONFIGURATION',
                'FISCAL_IDENTITY_NOT_FOUND',
                'channel_terminal_mismatch',
                'RETRY_AFTER_CONFIGURATION_CORRECTION',
                gen_random_uuid(),
                NOW(),
                NOW(),
                TRUE,
                FALSE,
                FALSE
            FROM discounts.statutory_discount_payable_basis_application_commands AS application
            WHERE application.parking_session_id = @parking_session_id
              AND application.applied_tariff_snapshot_id = @applied_tariff_snapshot_id
              AND application.command_status = 'APPLIED';
            """,
            connection);
        command.Parameters.Add("parking_session_id", NpgsqlDbType.Uuid).Value = parkingSessionId;
        command.Parameters.Add("applied_tariff_snapshot_id", NpgsqlDbType.Uuid).Value = appliedTariffSnapshotId;
        command.Parameters.Add("policy_reference_id", NpgsqlDbType.Uuid).Value = policyReferenceId;
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task ExpireTariffWithoutChangingLifecycleStateAsync(Guid tariffSnapshotId)
    {
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            UPDATE core.tariff_snapshots
            SET calculated_at = NOW() - INTERVAL '2 hours',
                expires_at = NOW() - INTERVAL '1 hour'
            WHERE tariff_snapshot_id = @tariff_snapshot_id;
            """,
            connection);
        command.Parameters.Add("tariff_snapshot_id", NpgsqlDbType.Uuid).Value = tariffSnapshotId;
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task<Guid> InsertPaymentAttemptAsync(
        Guid parkingSessionId,
        Guid tariffSnapshotId,
        string attemptStatus,
        bool isFinalized)
    {
        var paymentAttemptId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO core.payment_attempts (
                payment_attempt_id, parking_session_id, tariff_snapshot_id,
                idempotency_key, currency_code, amount, attempt_status,
                requested_at, expires_at, finalized_at, failure_reason_code,
                correlation_id, created_at,
                created_by_service_identity_id, updated_at,
                updated_by_service_identity_id, row_version)
            VALUES (
                @payment_attempt_id, @parking_session_id, @tariff_snapshot_id,
                @idempotency_key, 'PHP', 0,
                CAST(@attempt_status AS core.payment_attempt_status_enum),
                NOW(), NOW() + INTERVAL '15 minutes',
                CASE WHEN @is_finalized THEN NOW() ELSE NULL END,
                CASE WHEN @attempt_status = 'FAILED' THEN 'INTEGRATION_TEST_FAILED' ELSE NULL END,
                @correlation_id, NOW(),
                @service_identity_id, NOW(), @service_identity_id, 1);

            UPDATE core.tariff_snapshots
            SET snapshot_status = 'CONSUMED'::core.tariff_snapshot_status_enum,
                consumed_at = NOW(),
                updated_at = NOW(),
                updated_by_service_identity_id = @service_identity_id,
                row_version = row_version + 1
            WHERE tariff_snapshot_id = @tariff_snapshot_id
              AND snapshot_status = 'ACTIVE'::core.tariff_snapshot_status_enum;
            """,
            connection);
        command.Parameters.Add("payment_attempt_id", NpgsqlDbType.Uuid).Value = paymentAttemptId;
        command.Parameters.Add("parking_session_id", NpgsqlDbType.Uuid).Value = parkingSessionId;
        command.Parameters.Add("tariff_snapshot_id", NpgsqlDbType.Uuid).Value = tariffSnapshotId;
        command.Parameters.AddWithValue("idempotency_key", $"statutory-recalculation-payment-{paymentAttemptId:N}");
        command.Parameters.AddWithValue("attempt_status", attemptStatus);
        command.Parameters.AddWithValue("is_finalized", isFinalized);
        command.Parameters.Add("correlation_id", NpgsqlDbType.Uuid).Value = Guid.NewGuid();
        command.Parameters.Add("service_identity_id", NpgsqlDbType.Uuid).Value =
            Guid.Parse("12000000-0000-0000-0000-000000000001");
        (await command.ExecuteNonQueryAsync()).Should().Be(2);
        return paymentAttemptId;
    }

    private static async Task InsertPaymentAndExitFinalityAsync(Guid parkingSessionId, Guid paymentAttemptId)
    {
        var paymentConfirmationId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO core.payment_confirmations (
                payment_confirmation_id, payment_attempt_id, provider_outcome_id,
                payment_rail_id, provider_transaction_ref, currency_code,
                confirmed_amount, confirmation_status, verified_at, confirmed_at,
                correlation_id, created_at, created_by_service_identity_id)
            VALUES (
                @payment_confirmation_id, @payment_attempt_id, NULL,
                NULL, @provider_transaction_ref, 'PHP',
                0, 'RECORDED'::core.payment_confirmation_status_enum, NOW(), NOW(),
                @correlation_id, NOW(), @service_identity_id);

            INSERT INTO core.exit_authorizations (
                exit_authorization_id, parking_session_id, payment_attempt_id,
                payment_confirmation_id, authorization_token_hash,
                authorization_status, issued_at, expires_at, correlation_id,
                created_at, created_by_service_identity_id, updated_at,
                updated_by_service_identity_id, row_version)
            VALUES (
                gen_random_uuid(), @parking_session_id, @payment_attempt_id,
                @payment_confirmation_id, repeat('a', 64),
                'ISSUED'::core.exit_authorization_status_enum, NOW(), NOW() + INTERVAL '15 minutes',
                @correlation_id, NOW(), @service_identity_id, NOW(),
                @service_identity_id, 1);
            """,
            connection);
        command.Parameters.Add("payment_confirmation_id", NpgsqlDbType.Uuid).Value = paymentConfirmationId;
        command.Parameters.Add("payment_attempt_id", NpgsqlDbType.Uuid).Value = paymentAttemptId;
        command.Parameters.Add("parking_session_id", NpgsqlDbType.Uuid).Value = parkingSessionId;
        command.Parameters.AddWithValue("provider_transaction_ref", $"failed-finality-{paymentAttemptId:N}");
        command.Parameters.Add("correlation_id", NpgsqlDbType.Uuid).Value = Guid.NewGuid();
        command.Parameters.Add("service_identity_id", NpgsqlDbType.Uuid).Value =
            Guid.Parse("12000000-0000-0000-0000-000000000001");
        (await command.ExecuteNonQueryAsync()).Should().Be(2);
    }

    private static async Task<PaymentAttemptHistoryState> ReadPaymentAttemptHistoryAsync(Guid paymentAttemptId)
    {
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT payment_attempt_id, tariff_snapshot_id, attempt_status::text,
                   finalized_at, failure_reason_code, row_version
            FROM core.payment_attempts
            WHERE payment_attempt_id = @payment_attempt_id;
            """,
            connection);
        command.Parameters.Add("payment_attempt_id", NpgsqlDbType.Uuid).Value = paymentAttemptId;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return new PaymentAttemptHistoryState(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt64(5));
    }

    private static async Task<DateTimeOffset> ReadTariffConsumedAtAsync(Guid tariffSnapshotId)
    {
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT consumed_at FROM core.tariff_snapshots WHERE tariff_snapshot_id = @tariff_snapshot_id;",
            connection);
        command.Parameters.Add("tariff_snapshot_id", NpgsqlDbType.Uuid).Value = tariffSnapshotId;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync() || reader.IsDBNull(0))
        {
            throw new InvalidOperationException("Consumed tariff timestamp was not found.");
        }

        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static async Task AssertPriorConsumedTariffWasSupersededAsync(Guid tariffSnapshotId)
    {
        await using var connection = new NpgsqlConnection(
            CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT snapshot_status::text, consumed_at, superseded_by_tariff_snapshot_id
            FROM core.tariff_snapshots
            WHERE tariff_snapshot_id = @tariff_snapshot_id;
            """,
            connection);
        command.Parameters.Add("tariff_snapshot_id", NpgsqlDbType.Uuid).Value = tariffSnapshotId;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("SUPERSEDED");
        reader.IsDBNull(1).Should().BeFalse();
        reader.IsDBNull(2).Should().BeFalse();
    }

    private static async Task<AppliedStatutoryRevisionState> ReadAppliedStatutoryRevisionStateAsync(
        Guid parkingSessionId)
    {
        await using var connection = new NpgsqlConnection(CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT
                (SELECT COUNT(*)::int FROM core.tariff_snapshots WHERE parking_session_id = @parking_session_id),
                (SELECT COUNT(*)::int FROM core.tariff_snapshots
                  WHERE parking_session_id = @parking_session_id
                    AND snapshot_status = 'ACTIVE'::core.tariff_snapshot_status_enum),
                (SELECT COUNT(*)::int FROM core.tariff_snapshots
                  WHERE parking_session_id = @parking_session_id
                    AND statutory_discount_validation_id IS NOT NULL),
                (SELECT COUNT(*)::int FROM discounts.statutory_discount_payable_basis_applications
                  WHERE parking_session_id = @parking_session_id),
                (SELECT COUNT(*)::int FROM discounts.statutory_discount_decision_commands
                  WHERE parking_session_id = @parking_session_id),
                (SELECT COUNT(*)::int FROM core.payment_attempts WHERE parking_session_id = @parking_session_id),
                (SELECT COUNT(*)::int FROM core.fiscal_issuance_references WHERE parking_session_id = @parking_session_id),
                (SELECT COUNT(*)::int FROM core.exit_authorizations WHERE parking_session_id = @parking_session_id),
                application.gross_amount_minor_units,
                COALESCE(recalculation.gross_amount_minor_units, application.gross_amount_minor_units),
                COALESCE(recalculation.vat_amount_minor_units, application.vat_amount_minor_units),
                COALESCE(
                    recalculation.statutory_discount_amount_minor_units,
                    application.statutory_discount_amount_minor_units),
                COALESCE(
                    recalculation.final_payable_amount_minor_units,
                    application.final_payable_amount_minor_units),
                (SELECT COUNT(*)::int
                 FROM discounts.statutory_discount_payable_basis_recalculations
                 WHERE parking_session_id = @parking_session_id)
            FROM discounts.statutory_discount_payable_basis_applications AS application
            LEFT JOIN LATERAL (
                SELECT recalc.*
                FROM discounts.statutory_discount_payable_basis_recalculations AS recalc
                JOIN core.tariff_snapshots AS applied
                  ON applied.tariff_snapshot_id = recalc.applied_tariff_snapshot_id
                 AND applied.snapshot_status = 'ACTIVE'::core.tariff_snapshot_status_enum
                WHERE recalc.statutory_discount_payable_basis_application_id =
                      application.statutory_discount_payable_basis_application_id
                ORDER BY recalc.created_at DESC,
                         recalc.statutory_discount_payable_basis_recalculation_id DESC
                LIMIT 1
            ) AS recalculation ON TRUE
            WHERE application.parking_session_id = @parking_session_id
              AND application.application_status = 'APPLIED'::discounts.statutory_discount_payable_application_status_enum;
            """,
            connection);
        command.Parameters.Add("parking_session_id", NpgsqlDbType.Uuid).Value = parkingSessionId;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return new AppliedStatutoryRevisionState(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt64(10),
            reader.GetInt64(11),
            reader.GetInt64(12),
            reader.GetInt32(13));
    }

    private static async Task AssertRecalculationEvidenceIsImmutableAsync(Guid parkingSessionId)
    {
        await using var connection = new NpgsqlConnection(CentralPmsIntegrationTestConfiguration.RequireDatabaseConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            UPDATE discounts.statutory_discount_payable_basis_recalculations
            SET correlation_id = gen_random_uuid()
            WHERE parking_session_id = @parking_session_id;
            """,
            connection);
        command.Parameters.Add("parking_session_id", NpgsqlDbType.Uuid).Value = parkingSessionId;

        Func<Task> action = () => command.ExecuteNonQueryAsync();
        var exception = await action.Should().ThrowAsync<PostgresException>();
        exception.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    private static TariffSnapshot Tariff(
        Fixture fixture,
        Guid tariffSnapshotId,
        Guid parkingSessionId,
        DateTimeOffset expiresAt,
        string? tariffVersionReference = null,
        decimal amount = 100m) =>
        TariffSnapshot.Rehydrate(
            tariffSnapshotId,
            parkingSessionId,
            TariffSnapshotSourceType.Base,
            amount,
            0m,
            0m,
            amount,
            "PHP",
            amount,
            tariffVersionReference ?? fixture.ContinuityTariffVersion,
            null,
            DateTimeOffset.UtcNow,
            expiresAt,
            TariffSnapshotStatus.Active,
            null,
            null);

    private static bool InvokeQuoteComparison(TariffSnapshot existing, TariffSnapshot incoming)
    {
        var method = typeof(VendorParkingResolutionPersistence).GetMethod(
            "HasSameAuthoritativeQuote",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Authoritative quote comparison method was not found.");
        return (bool)(method.Invoke(null, [existing, incoming])
            ?? throw new InvalidOperationException("Authoritative quote comparison returned no result."));
    }

    private static bool InvokeRefreshQuoteComparison(TariffSnapshot existing, TariffSnapshot incoming)
    {
        var method = typeof(VendorParkingResolutionPersistence).GetMethod(
            "HasSameAuthoritativeQuoteForRefresh",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Authoritative refresh quote comparison method was not found.");
        return (bool)(method.Invoke(null, [existing, incoming])
            ?? throw new InvalidOperationException("Authoritative refresh quote comparison returned no result."));
    }

    private static TariffSnapshot ComparisonTariff(
        decimal amount,
        DateTimeOffset calculatedAt,
        Guid? parkingSessionId = null,
        string tariffVersionReference = "HIKCENTRAL-LIVE-V1") =>
        TariffSnapshot.Rehydrate(
            Guid.NewGuid(),
            parkingSessionId ?? Guid.NewGuid(),
            TariffSnapshotSourceType.Base,
            amount,
            0m,
            0m,
            amount,
            "PHP",
            amount,
            tariffVersionReference,
            null,
            calculatedAt,
            calculatedAt.AddMinutes(15),
            TariffSnapshotStatus.Active,
            null,
            null);

    private static TariffSnapshot AppliedComparisonTariff(decimal grossAmount, DateTimeOffset calculatedAt) =>
        TariffSnapshot.Rehydrate(
            Guid.NewGuid(),
            Guid.NewGuid(),
            TariffSnapshotSourceType.StatutoryAdjusted,
            grossAmount,
            446.43m,
            0m,
            0m,
            "PHP",
            grossAmount,
            "1|STATUTORY_DISCOUNT_APPLIED",
            null,
            calculatedAt,
            calculatedAt.AddMinutes(15),
            TariffSnapshotStatus.Active,
            null,
            null);

    private sealed record Fixture(
        Guid SiteGroupId,
        Guid SiteId,
        string? TicketReference,
        string PlateNumber,
        string VendorSessionReference,
        string ContinuityTariffVersion,
        DateTimeOffset EntryTime)
    {
        public string VendorSystemCode { get; init; } = $"VENDOR-{Guid.NewGuid():N}";
        public PersistVendorParkingResolutionRequest Request { get; init; } = null!;
    }

    private sealed record AppliedStatutoryRevisionState(
        int TotalTariffSnapshots,
        int ActiveTariffSnapshots,
        int StatutoryAdjustedSnapshots,
        int PayableBasisApplications,
        int DecisionCommands,
        int PaymentAttempts,
        int FiscalReferences,
        int ExitAuthorizations,
        long OriginalApplicationGrossMinorUnits,
        long CurrentGrossMinorUnits,
        long CurrentVatMinorUnits,
        long CurrentStatutoryDiscountMinorUnits,
        long CurrentPayableMinorUnits,
        int RecalculationHistoryCount);

    private sealed record PaymentAttemptHistoryState(
        Guid PaymentAttemptId,
        Guid TariffSnapshotId,
        string AttemptStatus,
        DateTimeOffset FinalizedAt,
        string? FailureReasonCode,
        long RowVersion);

    private sealed record StatutoryLineageState(
        Guid ValidationId,
        Guid ApplicationId,
        Guid DecisionCommandId,
        Guid OriginalTariffSnapshotId,
        Guid? AppliedPolicyReferenceId,
        DateTimeOffset DecisionTimestamp);
}
