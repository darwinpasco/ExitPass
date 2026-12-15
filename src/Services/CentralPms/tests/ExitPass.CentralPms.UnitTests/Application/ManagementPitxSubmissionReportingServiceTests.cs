using ExitPass.CentralPms.Application.ManagementPlatform;
using FluentAssertions;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Application;

public sealed class ManagementPitxSubmissionReportingServiceTests
{
    private static readonly Guid UserId = Guid.Parse("54000000-0000-0000-0000-000000000001");
    private static readonly Guid SessionId = Guid.Parse("54000000-0000-0000-0000-000000000002");
    private static readonly Guid SiteId = Guid.Parse("54000000-0000-0000-0000-000000000003");
    private static readonly Guid OtherSiteId = Guid.Parse("54000000-0000-0000-0000-000000000004");
    private static readonly Guid SiteGroupId = Guid.Parse("54000000-0000-0000-0000-000000000005");
    private static readonly Guid DeliveryId = Guid.Parse("54000000-0000-0000-0000-000000000006");
    private static readonly Guid EventId = Guid.Parse("54000000-0000-0000-0000-000000000007");
    private static readonly Guid CorrelationId = Guid.Parse("54000000-0000-0000-0000-000000000008");
    private static readonly Guid SourceInstanceId = Guid.Parse("54000000-0000-0000-0000-000000000009");
    private static readonly Guid SitePosServerId = Guid.Parse("54000000-0000-0000-0000-000000000010");
    private static readonly Guid FiscalIdentityId = Guid.Parse("54000000-0000-0000-0000-000000000011");
    private static readonly Guid StreamId = Guid.Parse("54000000-0000-0000-0000-000000000012");
    private static readonly Guid TerminalId = Guid.Parse("54000000-0000-0000-0000-000000000013");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-14T04:00:00Z");

    [Fact]
    public async Task ListSites_WhenPermissionOrScopeDenied_DoesNotReadMiddlewareAndAuditsDenial()
    {
        var authorization = new FakeAuthorization
        {
            Result = new(ManagementPitxSubmissionAuthorizationStatus.Denied, [])
        };
        var source = new FakeSource();

        var result = await Service(authorization, source).ListSitesAsync(Actor(), CorrelationId, CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.PermissionOrScopeDenied);
        source.CallCount.Should().Be(0);
        authorization.Audits.Should().ContainSingle(record =>
            record.Result == "DENIED" && record.ReasonCode == "PERMISSION_OR_SCOPE_DENIED");
    }

    [Fact]
    public async Task Read_WhenRequestedSiteIsOutsideAuthorizedPopulation_ConcealsBeforeMiddlewareRead()
    {
        var authorization = Authorized();
        var source = new FakeSource();

        var result = await Service(authorization, source).ReadAsync(
            Actor(),
            Query(siteId: OtherSiteId),
            CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.NotFound);
        result.ErrorCode.Should().Be(ManagementPitxSubmissionReportingValues.SiteNotFoundOrDenied);
        source.CallCount.Should().Be(0);
        authorization.Audits.Should().ContainSingle(record => record.ReasonCode == "SITE_SCOPE_CONCEALED");
    }

    [Fact]
    public async Task Read_WithAuthorizedFilters_PreservesCutoffStalenessAndExactBindings()
    {
        var authorization = Authorized();
        var source = new FakeSource { Result = Available(stale: true, limit: 25, offset: 25, total: 26) };
        var query = Query(
            from: new DateOnly(2026, 12, 10),
            through: new DateOnly(2026, 12, 14),
            invoice: "SI-00000000000018",
            terminalId: TerminalId,
            state: "accepted",
            search: "EP-18",
            page: 2,
            pageSize: 25);

        var result = await Service(authorization, source).ReadAsync(Actor(), query, CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.Success);
        result.Value!.Environment.Should().Be("DEV");
        result.Value.Site.SiteId.Should().Be(SiteId);
        result.Value.Page.Should().Be(2);
        result.Value.Monitoring.Stale.Should().BeTrue();
        result.Value.CutoffUtc.Should().Be(Now.AddMinutes(-1));
        result.Value.RequestedFilters.Should().BeEquivalentTo(new ManagementPitxSubmissionRequestedFilters(
            new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 14), "SI-00000000000018", TerminalId, "Accepted", "EP-18"));
        source.CallCount.Should().Be(1);
        source.Request.Should().BeEquivalentTo(new
        {
            SourceInstanceId,
            SitePosServerId,
            FiscalIdentityId,
            StreamId,
            Currency = "PHP",
            ConfigurationRevision = "dev-source-v2",
            InvoiceNumber = "SI-00000000000018",
            TerminalId,
            State = "Accepted",
            Search = "EP-18",
            Offset = 25,
            Limit = 25,
            ObservationStaleAfterSeconds = 300
        });
        authorization.Audits.Should().ContainSingle(record =>
            record.Result == "SUCCESS" && record.ReasonCode == "STALE_REPORT_RETURNED");
    }

    [Fact]
    public async Task Detail_WhenSourceReturnsDifferentDelivery_ConcealsResponse()
    {
        var authorization = Authorized();
        var source = new FakeSource
        {
            Result = Available(rows:
            [
                Row(Guid.Parse("54000000-0000-0000-0000-000000000099"))
            ], limit: 1)
        };

        var result = await Service(authorization, source).ReadAsync(
            Actor(),
            Query(deliveryId: DeliveryId, pageSize: 50),
            CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.NotFound);
        result.ErrorCode.Should().Be(ManagementPitxSubmissionReportingValues.EntryNotFoundOrDenied);
        source.CallCount.Should().Be(1);
        source.Request!.Limit.Should().Be(1);
        source.Request.Offset.Should().Be(0);
    }

    [Fact]
    public async Task Detail_WhenSourceOmitsBoundHistory_RejectsBeforePresentation()
    {
        var authorization = Authorized();
        var available = Available(limit: 1);
        var source = new FakeSource
        {
            Result = available with { Data = available.Data! with { History = null } }
        };

        var result = await Service(authorization, source).ReadAsync(
            Actor(),
            Query(deliveryId: DeliveryId),
            CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.SourceUnavailable);
        result.Value.Should().BeNull();
        authorization.Audits.Should().ContainSingle(record => record.ReasonCode == "SOURCE_RESPONSE_UNAVAILABLE_OR_INVALID");
    }

    [Fact]
    public async Task Read_WhenSourceRowsDoNotMatchConfiguredStream_RejectsBeforePresentation()
    {
        var authorization = Authorized();
        var available = Available();
        var source = new FakeSource
        {
            Result = available with
            {
                Data = available.Data! with
                {
                    Rows = [Row(DeliveryId) with { StreamId = Guid.NewGuid() }]
                }
            }
        };

        var result = await Service(authorization, source).ReadAsync(Actor(), Query(), CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.SourceUnavailable);
        result.Value.Should().BeNull();
        authorization.Audits.Should().ContainSingle(record => record.ReasonCode == "SOURCE_RESPONSE_UNAVAILABLE_OR_INVALID");
    }

    [Fact]
    public async Task Read_WhenPrimaryStateTotalsDoNotReconcile_RejectsBeforePresentation()
    {
        var authorization = Authorized();
        var available = Available();
        var source = new FakeSource
        {
            Result = available with
            {
                Data = available.Data! with
                {
                    Summary = new ManagementPitxSubmissionSummary(
                        2,
                        new Dictionary<string, long> { ["Accepted"] = 1 },
                        1,
                        1)
                }
            }
        };

        var result = await Service(authorization, source).ReadAsync(Actor(), Query(), CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.SourceUnavailable);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task Read_WhenPrimaryStateSetIsIncompleteEvenIfSumMatches_RejectsBeforePresentation()
    {
        var authorization = Authorized();
        var available = Available();
        var source = new FakeSource
        {
            Result = available with
            {
                Data = available.Data! with
                {
                    Summary = new ManagementPitxSubmissionSummary(
                        1,
                        new Dictionary<string, long> { ["Accepted"] = 1 },
                        1,
                        1)
                }
            }
        };

        var result = await Service(authorization, source).ReadAsync(Actor(), Query(), CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.SourceUnavailable);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task Read_WhenSourceRowDoesNotMatchExactInvoiceFilter_RejectsBeforePresentation()
    {
        var authorization = Authorized();
        var source = new FakeSource { Result = Available() };

        var result = await Service(authorization, source).ReadAsync(
            Actor(),
            Query(invoice: "SI-00000000000019"),
            CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.SourceUnavailable);
        result.Value.Should().BeNull();
        authorization.Audits.Should().ContainSingle(record => record.ReasonCode == "SOURCE_RESPONSE_UNAVAILABLE_OR_INVALID");
    }

    [Fact]
    public async Task ListSites_WhenAuthorizationSourceUnavailable_AuditsFailureRatherThanDenial()
    {
        var authorization = new FakeAuthorization
        {
            Result = new(ManagementPitxSubmissionAuthorizationStatus.SourceUnavailable, [])
        };
        var source = new FakeSource();

        var result = await Service(authorization, source).ListSitesAsync(Actor(), CorrelationId, CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.SourceUnavailable);
        authorization.Audits.Should().ContainSingle(record =>
            record.Result == "FAILED" && record.ReasonCode == "AUTHORIZATION_SOURCE_UNAVAILABLE");
        source.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 50, null)]
    [InlineData(1, 101, null)]
    [InlineData(1, 50, "not-a-state")]
    public async Task Read_WhenFiltersAreInvalid_RejectsBeforeAuthorizationOrSource(int page, int pageSize, string? state)
    {
        var authorization = Authorized();
        var source = new FakeSource();

        var result = await Service(authorization, source).ReadAsync(
            Actor(),
            Query(page: page, pageSize: pageSize, state: state),
            CancellationToken.None);

        result.Outcome.Should().Be(ManagementPitxSubmissionReportingOutcome.InvalidRequest);
        authorization.ResolveCount.Should().Be(0);
        source.CallCount.Should().Be(0);
    }

    private static ManagementPitxSubmissionReportingService Service(
        FakeAuthorization authorization,
        FakeSource source) =>
        new(authorization, source, Options(), new FixedTimeProvider(Now));

    private static ManagementPitxSubmissionActor Actor() => new(UserId, SessionId);

    private static FakeAuthorization Authorized() => new()
    {
        Result = new(
            ManagementPitxSubmissionAuthorizationStatus.Resolved,
            [new ManagementPitxSubmissionSite(SiteId, "PITX Level 3", SiteGroupId, "PITX")])
    };

    private static ManagementPitxSubmissionReportingOptions Options() => new()
    {
        Enabled = true,
        EnvironmentName = "DEV",
        ServiceIdentityId = Guid.Parse("54000000-0000-0000-0000-000000000014"),
        SecretMountRoot = "/dev-private",
        TimeoutSeconds = 10,
        ObservationStaleAfterSeconds = 300,
        Endpoints =
        [
            new ManagementPitxSubmissionReportingEndpointOptions
            {
                SiteId = SiteId,
                BaseUrl = "https://pitx-report.internal/",
                ApiKeyFile = "/dev-private/pitx-report/key",
                SourceInstanceId = SourceInstanceId,
                SitePosServerId = SitePosServerId,
                FiscalIdentityId = FiscalIdentityId,
                StreamId = StreamId,
                Currency = "PHP",
                ConfigurationRevision = "dev-source-v2"
            }
        ]
    };

    private static ManagementPitxSubmissionQuery Query(
        Guid? siteId = null,
        DateOnly? from = null,
        DateOnly? through = null,
        string? invoice = null,
        Guid? terminalId = null,
        string? state = null,
        string? search = null,
        int page = 1,
        int pageSize = 50,
        Guid? deliveryId = null) =>
        new(siteId ?? SiteId, from, through, invoice, terminalId, state, search, page, pageSize, CorrelationId, deliveryId);

    private static ManagementPitxSubmissionSourceResult Available(
        bool stale = false,
        IReadOnlyList<ManagementPitxSubmissionRow>? rows = null,
        int limit = 50,
        int offset = 0,
        long total = 1)
    {
        var returnedRows = rows ?? [Row(DeliveryId)];
        return new(
            ManagementPitxSubmissionSourceAvailability.Available,
            "REPORT_AVAILABLE",
            Now,
            new ManagementPitxSubmissionSourceData(
                Now.AddMinutes(-1),
                new ManagementPitxSubmissionMonitoring("AVAILABLE", "Running", Now.AddSeconds(-3), stale, "Fresh", "Disabled"),
                [new ManagementPitxSubmissionCoverage(StreamId, SourceInstanceId, SitePosServerId, FiscalIdentityId, "PHP", 18, 18, 18, Now.AddSeconds(-3), "Running", stale, true, true, "Current retained coverage")],
                new ManagementPitxSubmissionSummary(total, PrimaryStates(total), 1, 1),
                offset,
                limit,
                false,
                returnedRows,
                limit == 1 ? History(returnedRows[0].DeliveryId!.Value) : null,
                "Read-only retained evidence"));
    }

    private static IReadOnlyDictionary<string, long> PrimaryStates(long accepted) =>
        ManagementPitxSubmissionReportingValues.SupportedStates.ToDictionary(
            state => state,
            state => string.Equals(state, "Accepted", StringComparison.Ordinal) ? accepted : 0L,
            StringComparer.Ordinal);

    private static ManagementPitxSubmissionHistory History(Guid deliveryId) =>
        new(
            EventId,
            deliveryId,
            0,
            100,
            false,
            false,
            [new ManagementPitxSubmissionAttempt(
                "attempt-safe-18",
                deliveryId.ToString("D"),
                "Submit",
                1,
                CorrelationId.ToString("D"),
                Now.AddMinutes(-10),
                Now.AddMinutes(-9),
                "Acknowledged",
                "receipt-18",
                "SUCCESS",
                null)],
            [],
            null);

    private static ManagementPitxSubmissionRow Row(Guid deliveryId) =>
        new(
            EventId,
            deliveryId,
            StreamId,
            18,
            "Sale",
            "event-18",
            Guid.Parse("54000000-0000-0000-0000-000000000015"),
            "SI-00000000000018",
            new DateOnly(2026, 12, 10),
            Now.AddHours(-2),
            Now.AddHours(-2),
            "FISCAL_NUMBER_ASSIGNED_AT",
            TerminalId,
            "PHP",
            "WEBPAY",
            new ManagementPitxSubmissionAmount("Gross", "50.00", "PHP", 2, 5000, null, null),
            null,
            "Accepted",
            "Accepted",
            "Acquired",
            "Eligible",
            true,
            "receipt-18",
            true,
            "final-18",
            null,
            [],
            1,
            1,
            Now.AddMinutes(-10),
            Now.AddMinutes(-9),
            Now.AddMinutes(-8),
            Now.AddMinutes(-8),
            [],
            []);

    private sealed class FakeAuthorization : IManagementPitxSubmissionAuthorizationRepository
    {
        public ManagementPitxSubmissionAuthorizationResult Result { get; set; } =
            new(ManagementPitxSubmissionAuthorizationStatus.Resolved, []);
        public int ResolveCount { get; private set; }
        public List<ManagementPitxSubmissionAuditRecord> Audits { get; } = [];

        public Task<ManagementPitxSubmissionAuthorizationResult> ResolveSitesAsync(
            ManagementPitxSubmissionActor actor,
            string permission,
            CancellationToken cancellationToken)
        {
            ResolveCount++;
            permission.Should().Be(ManagementPitxSubmissionReportingValues.Permission);
            return Task.FromResult(Result);
        }

        public Task RecordAuditAsync(ManagementPitxSubmissionAuditRecord record, CancellationToken cancellationToken)
        {
            Audits.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSource : IManagementPitxSubmissionSource
    {
        public ManagementPitxSubmissionSourceResult Result { get; set; } = Available();
        public int CallCount { get; private set; }
        public ManagementPitxSubmissionSourceRequest? Request { get; private set; }

        public Task<ManagementPitxSubmissionSourceResult> ReadAsync(
            Guid siteId,
            ManagementPitxSubmissionSourceRequest request,
            Guid correlationId,
            CancellationToken cancellationToken)
        {
            CallCount++;
            siteId.Should().Be(SiteId);
            correlationId.Should().Be(CorrelationId);
            Request = request;
            return Task.FromResult(Result);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
