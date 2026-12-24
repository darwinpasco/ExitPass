using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ExitPass.CentralPms.Api.Endpoints;
using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Infrastructure.ManagementPlatform;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ExitPass.CentralPms.UnitTests.Infrastructure;

public sealed class HttpManagementPitxSubmissionSourceTests
{
    private static readonly Guid SiteId = Guid.Parse("55000000-0000-0000-0000-000000000001");
    private static readonly Guid SourceInstanceId = Guid.Parse("55000000-0000-0000-0000-000000000002");
    private static readonly Guid SitePosServerId = Guid.Parse("55000000-0000-0000-0000-000000000003");
    private static readonly Guid FiscalIdentityId = Guid.Parse("55000000-0000-0000-0000-000000000004");
    private static readonly Guid StreamId = Guid.Parse("55000000-0000-0000-0000-000000000005");
    private static readonly Guid TerminalId = Guid.Parse("55000000-0000-0000-0000-000000000006");
    private static readonly Guid ServiceIdentityId = Guid.Parse("55000000-0000-0000-0000-000000000007");
    private static readonly Guid CorrelationId = Guid.Parse("55000000-0000-0000-0000-000000000008");

    [Fact]
    public async Task Read_SendsOnlyConfiguredPopulationAndDedicatedServiceCredentials()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        HttpRequestMessage? captured = null;
        string? body = null;
        var handler = new DelegateHandler(async request =>
        {
            captured = request;
            body = await request.Content!.ReadAsStringAsync();
            return AvailableResponse();
        });
        var source = Source(handler, secret);

        var result = await source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        result.Availability.Should().Be(ManagementPitxSubmissionSourceAvailability.Available);
        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Post);
        captured.RequestUri.Should().Be("https://pitx-report.internal/v1/operations/submission-report/query");
        captured.Headers.GetValues("X-ExitPass-Service-Identity").Should().Equal(ServiceIdentityId.ToString("D"));
        captured.Headers.GetValues("X-ExitPass-Pitx-Report-Key").Should().Equal("report-key-test-value");
        captured.Headers.GetValues("X-Correlation-Id").Should().Equal(CorrelationId.ToString("D"));

        using var json = JsonDocument.Parse(body!);
        var root = json.RootElement;
        root.GetProperty("sourceInstanceId").GetGuid().Should().Be(SourceInstanceId);
        root.GetProperty("sitePosServerId").GetGuid().Should().Be(SitePosServerId);
        root.GetProperty("fiscalIdentityId").GetGuid().Should().Be(FiscalIdentityId);
        root.GetProperty("streamId").GetGuid().Should().Be(StreamId);
        root.GetProperty("terminalId").GetGuid().Should().Be(TerminalId);
        root.GetProperty("invoiceNumber").GetString().Should().Be("SI-00000000000018");
        root.GetProperty("configurationRevision").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("attemptOffset").GetInt32().Should().Be(7);
        root.GetProperty("controlOffset").GetInt32().Should().Be(7);
        var lowerBody = body!.ToLowerInvariant();
        lowerBody.Should().NotContain("actor");
        lowerBody.Should().NotContain("userid");
        lowerBody.Should().NotContain("storepath");
        lowerBody.Should().NotContain("populationreference");
        body.Should().NotContain("report-key-test-value");
    }

    [Fact]
    public async Task Read_ActiveV4BindingDoesNotFilterRetainedV2Rows()
    {
        const string activeRevision = "dev-source-report-v4";
        const string retainedRevision = "dev-source-v2";
        using var secret = new TemporarySecret("report-key-test-value");
        var options = Options(secret);
        options.Endpoints[0].ConfigurationRevision = activeRevision;
        var handler = new DelegateHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var recordRevisionFilter = body.RootElement.GetProperty("configurationRevision");
            var includesRetainedRow = recordRevisionFilter.ValueKind == JsonValueKind.Null ||
                string.Equals(recordRevisionFilter.GetString(), retainedRevision, StringComparison.Ordinal);
            return AvailableResponse(
                includeSubmittedRow: includesRetainedRow,
                configurationRevision: activeRevision);
        });
        var source = new HttpManagementPitxSubmissionSource(new HttpClient(handler), options);

        var result = await source.ReadAsync(
            SiteId,
            Request() with { ConfigurationRevision = activeRevision },
            CorrelationId,
            CancellationToken.None);

        result.Availability.Should().Be(ManagementPitxSubmissionSourceAvailability.Available);
        result.Data.Should().NotBeNull();
        result.Data!.Rows.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, ManagementPitxSubmissionSourceAvailability.InvalidRequest)]
    [InlineData(HttpStatusCode.NotFound, ManagementPitxSubmissionSourceAvailability.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, ManagementPitxSubmissionSourceAvailability.Forbidden)]
    [InlineData(HttpStatusCode.Forbidden, ManagementPitxSubmissionSourceAvailability.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ManagementPitxSubmissionSourceAvailability.Unavailable)]
    public async Task Read_MapsHostStatusWithoutTreatingErrorsAsRows(
        HttpStatusCode statusCode,
        ManagementPitxSubmissionSourceAvailability expected)
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(statusCode))), secret);

        var result = await source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        result.Availability.Should().Be(expected);
        result.Data.Should().BeNull();
        result.Code.Should().Be("PITX_SUBMISSION_REPORT_HOST_REJECTED");
    }

    [Fact]
    public async Task Read_RetainsTypedChecksumsAndProviderFinalityFacts()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(new DelegateHandler(_ => Task.FromResult(AvailableResponse(includeEvidence: true))), secret);

        var result = await source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        var evidence = result.Data!.History!.EvidenceDetails!;
        evidence.SubmittedChecksum.Should().BeEquivalentTo(new
        {
            Algorithm = "SHA-256",
            Value = "TRANSACTION-CHECKSUM",
            Basis = "transaction"
        });
        evidence.SubmittedEnvelopeChecksum.Should().BeEquivalentTo(new
        {
            Algorithm = "SHA-256",
            Value = "ENVELOPE-CHECKSUM",
            Basis = "submitted-envelope"
        });
        evidence.Final.Should().BeEquivalentTo(new
        {
            RuleVersion = "pitx-v1",
            ValidationStatus = "VALID",
            JobStatus = "COMPLETED",
            IsVoided = false,
            IsVoidedPresent = true,
            HttpStatus = 200,
            Success = true
        }, options => options.ExcludingMissingMembers());
    }

    [Fact]
    public async Task Read_PreservesSubmittedFinancialValuesSeparatelyFromSourcePayable()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(AvailableResponse(includeSubmittedRow: true))),
            secret);

        var result = await source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        var row = result.Data!.Rows.Should().ContainSingle().Subject;
        row.SourcePayable.Should().BeEquivalentTo(new
        {
            Name = "NET_PAYABLE",
            Amount = "50.00",
            Currency = "PHP",
            AmountMinorUnits = 5000L
        }, options => options.ExcludingMissingMembers());
        row.SubmittedValues.Should().BeEquivalentTo([
            new
            {
                Name = "GROSS_AMOUNT",
                Amount = "50.00",
                Currency = "PHP",
                AmountMinorUnits = 5000L,
                MappingVersion = "pitx-v1"
            },
            new
            {
                Name = "DISCOUNT_AMOUNT",
                Amount = "0.00",
                Currency = "PHP",
                AmountMinorUnits = 0L,
                MappingVersion = "pitx-v1"
            }
        ], options => options.ExcludingMissingMembers().WithStrictOrdering());
    }

    [Fact]
    public async Task Read_PreservesSourceFactsAndExplicitFinancialComparisonsWithoutReinterpretingThem()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(AvailableResponse(
                includeEvidence: true,
                includeSubmittedRow: true))),
            secret);

        var result = await source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        var row = result.Data!.Rows.Should().ContainSingle().Subject;
        row.SourceFacts!.CompletionChannel.Should().BeEquivalentTo(new
        {
            Value = "ASSISTED_PAYMENT_TERMINAL",
            State = "Available",
            Provenance = "reference_context.completion_channel"
        }, options => options.ExcludingMissingMembers());
        row.SourceFacts.RequestOrigin.Value.Should().Be("OPERATOR_CONSOLE");
        row.SourceFacts.CanonicalFinancial!.Amounts.Should().ContainEquivalentOf(new
        {
            Name = "VAT_AMOUNT",
            AmountMinorUnits = 0L,
            Currency = "PHP"
        });
        row.SourceFacts.Supplement!.IssuedInvoice!.Amounts.Should().ContainEquivalentOf(new
        {
            Name = "VAT_AMOUNT",
            AmountMinorUnits = 536L,
            Currency = "PHP"
        });
        row.FinancialComparisons.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Name = "ISSUED_INVOICE_VAT_VS_AS_SUBMITTED_VAT",
            State = "Conflict",
            LeftView = "IssuedInvoice",
            RightView = "AsSubmitted",
            LeftMinorUnits = 536L,
            RightMinorUnits = 0L,
            Currency = "PHP"
        }, options => options.ExcludingMissingMembers());
        result.Data.History!.SourceFacts.Should().BeEquivalentTo(row.SourceFacts);
        result.Data.History.FinancialComparisons.Should().BeEquivalentTo(row.FinancialComparisons);
    }

    [Fact]
    public async Task Read_PreservesAnEmptySubmittedValueSetAsAvailable()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(AvailableResponse(
                includeSubmittedRow: true,
                emptySubmittedValues: true))),
            secret);

        var result = await source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        result.Data!.Rows.Should().ContainSingle().Which.SubmittedValues.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_ThroughManagementEndpoint_PreservesSubmittedFinancialValuesInHttpJson()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(AvailableResponse(includeSubmittedRow: true))),
            secret);
        var options = Options(secret);
        var service = new ManagementPitxSubmissionReportingService(
            new AuthorizedSiteRepository(),
            source,
            options,
            TimeProvider.System);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IIdentityAdministrationActorAccessor>(new FixedActorAccessor());
        builder.Services.AddSingleton<IManagementPitxSubmissionReportingService>(service);
        await using var app = builder.Build();
        app.MapManagementPitxSubmissionReportingEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(dataSource => dataSource.Endpoints)
            .Single(candidate => string.Equals(
                candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName,
                "ListManagementPitxSubmissions",
                StringComparison.Ordinal));
        var context = new DefaultHttpContext
        {
            RequestServices = app.Services
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/v1/management-platform/reports/pitx-submissions";
        context.Request.QueryString = QueryString.Create("siteReference", SiteId.ToString("D"));
        context.Request.Headers["X-Correlation-Id"] = CorrelationId.ToString("D");
        context.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var submitted = document.RootElement.GetProperty("rows")[0].GetProperty("submittedValues");
        submitted.GetArrayLength().Should().Be(2);
        submitted[0].GetProperty("name").GetString().Should().Be("GROSS_AMOUNT");
        submitted[0].GetProperty("amount").GetString().Should().Be("50.00");
        submitted[0].GetProperty("currency").GetString().Should().Be("PHP");
        submitted[0].GetProperty("mappingVersion").GetString().Should().Be("pitx-v1");
        submitted[0].GetProperty("sourceTotalId").GetGuid().Should().Be(
            Guid.Parse("55000000-0000-4000-8000-000000000024"));
        submitted[1].GetProperty("name").GetString().Should().Be("DISCOUNT_AMOUNT");
        submitted[1].GetProperty("amount").GetString().Should().Be("0.00");
        submitted[1].GetProperty("currency").GetString().Should().Be("PHP");
        submitted[1].GetProperty("amountMinorUnits").GetInt64().Should().Be(0L);
        submitted[1].GetProperty("mappingVersion").GetString().Should().Be("pitx-v1");
        submitted[1].GetProperty("sourceTotalId").ValueKind.Should().Be(JsonValueKind.Null);
        var sourceFacts = document.RootElement.GetProperty("rows")[0].GetProperty("sourceFacts");
        sourceFacts.GetProperty("completionChannel").GetProperty("value").GetString()
            .Should().Be("ASSISTED_PAYMENT_TERMINAL");
        sourceFacts.GetProperty("requestOrigin").GetProperty("value").GetString()
            .Should().Be("OPERATOR_CONSOLE");
        sourceFacts.GetProperty("supplement").GetProperty("issuedInvoice").GetProperty("amounts")[0]
            .GetProperty("amountMinorUnits").GetInt64().Should().Be(536L);
        var comparisons = document.RootElement.GetProperty("rows")[0].GetProperty("financialComparisons");
        comparisons.GetArrayLength().Should().Be(1);
        comparisons[0].GetProperty("state").GetString().Should().Be("Conflict");
        comparisons[0].GetProperty("leftMinorUnits").GetInt64().Should().Be(536L);
        comparisons[0].GetProperty("rightMinorUnits").GetInt64().Should().Be(0L);
    }

    [Fact]
    public async Task Read_WhenBodyStallsAfterHeaders_AppliesOneDeadlineToTheBody()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new DelayedJsonContent(AvailablePayload(), TimeSpan.FromSeconds(2))
            })),
            secret,
            timeoutSeconds: 1);

        var started = DateTimeOffset.UtcNow;
        var action = () => source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        await action.Should().ThrowAsync<ManagementPitxSubmissionSourceUnavailableException>()
            .WithMessage("PITX_SUBMISSION_REPORT_HOST_UNAVAILABLE");
        (DateTimeOffset.UtcNow - started).Should().BeLessThan(TimeSpan.FromMilliseconds(1750));
    }

    [Fact]
    public async Task Read_WhenCallerCancelsDuringBody_PropagatesPromptly()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var content = new DelayedJsonContent(AvailablePayload(), TimeSpan.FromSeconds(2));
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            })),
            secret,
            timeoutSeconds: 10);
        using var cancellation = new CancellationTokenSource();
        var read = source.ReadAsync(SiteId, Request(), CorrelationId, cancellation.Token);

        try
        {
            await content.BodyReadStarted.WaitAsync(TimeSpan.FromSeconds(1));
            var started = DateTimeOffset.UtcNow;
            cancellation.Cancel();

            var action = async () => await read;
            await action.Should().ThrowAsync<OperationCanceledException>();
            (DateTimeOffset.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(1));
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception)
            {
                // Bounded cleanup only; the assertion above owns the observed cancellation result.
            }
        }
    }

    [Fact]
    public async Task Read_RejectsMismatchedSiteBindingBeforeTransport()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var handler = new DelegateHandler(_ => Task.FromResult(AvailableResponse()));
        var source = Source(handler, secret);
        var mismatched = Request() with { StreamId = Guid.NewGuid() };

        var action = () => source.ReadAsync(SiteId, mismatched, CorrelationId, CancellationToken.None);

        await action.Should().ThrowAsync<ManagementPitxSubmissionSourceUnavailableException>()
            .WithMessage("PITX_SUBMISSION_REPORT_BINDING_INVALID");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Read_RejectsMismatchedActiveRevisionBeforeTransport()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var handler = new DelegateHandler(_ => Task.FromResult(AvailableResponse()));
        var source = Source(handler, secret);

        var action = () => source.ReadAsync(
            SiteId,
            Request() with { ConfigurationRevision = "stale-source-revision" },
            CorrelationId,
            CancellationToken.None);

        await action.Should().ThrowAsync<ManagementPitxSubmissionSourceUnavailableException>()
            .WithMessage("PITX_SUBMISSION_REPORT_BINDING_INVALID");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Read_RejectsResponseFromUnexpectedActiveRevision()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var source = Source(
            new DelegateHandler(_ => Task.FromResult(AvailableResponse(
                configurationRevision: "unexpected-source-revision"))),
            secret);

        var action = () => source.ReadAsync(SiteId, Request(), CorrelationId, CancellationToken.None);

        await action.Should().ThrowAsync<ManagementPitxSubmissionSourceUnavailableException>()
            .WithMessage("PITX_SUBMISSION_REPORT_POPULATION_MISMATCH");
    }

    [Fact]
    public void Validate_RequiresHttpsExactRootAndSecretInsideConfiguredMount()
    {
        using var secret = new TemporarySecret("report-key-test-value");
        var options = Options(secret);
        ManagementPitxSubmissionReportingRegistration.Validate(options).Should().BeEmpty();

        options.Endpoints[0].BaseUrl = "http://pitx-report.internal/unsafe";
        options.Endpoints[0].ApiKeyFile = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.key");

        ManagementPitxSubmissionReportingRegistration.Validate(options).Should().Contain([
            "PITX_SUBMISSION_REPORT_ENDPOINT_URL_INVALID",
            "PITX_SUBMISSION_REPORT_CREDENTIAL_REFERENCE_INVALID"]);
    }

    private static HttpManagementPitxSubmissionSource Source(
        DelegateHandler handler,
        TemporarySecret secret,
        int timeoutSeconds = 10) =>
        new(new HttpClient(handler), Options(secret, timeoutSeconds));

    private static ManagementPitxSubmissionReportingOptions Options(
        TemporarySecret secret,
        int timeoutSeconds = 10) => new()
    {
        Enabled = true,
        EnvironmentName = "DEV",
        ServiceIdentityId = ServiceIdentityId,
        SecretMountRoot = secret.Root,
        TimeoutSeconds = timeoutSeconds,
        ObservationStaleAfterSeconds = 300,
        Endpoints =
        [
            new ManagementPitxSubmissionReportingEndpointOptions
            {
                SiteId = SiteId,
                BaseUrl = "https://pitx-report.internal/",
                ApiKeyFile = secret.Path,
                SourceInstanceId = SourceInstanceId,
                SitePosServerId = SitePosServerId,
                FiscalIdentityId = FiscalIdentityId,
                StreamId = StreamId,
                Currency = "PHP",
                ConfigurationRevision = "dev-source-v2"
            }
        ]
    };

    private static ManagementPitxSubmissionSourceRequest Request() => new(
        SourceInstanceId,
        SitePosServerId,
        FiscalIdentityId,
        StreamId,
        "PHP",
        "dev-source-v2",
        new DateOnly(2026, 12, 10),
        new DateOnly(2026, 12, 14),
        "SI-00000000000018",
        TerminalId,
        "Accepted",
        "event-18",
        null,
        50,
        0,
        100,
        7,
        300);

    private static HttpResponseMessage AvailableResponse(
        bool includeEvidence = false,
        bool includeSubmittedRow = false,
        bool emptySubmittedValues = false,
        string configurationRevision = "dev-source-v2") => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(AvailablePayload(
            includeEvidence,
            includeSubmittedRow,
            emptySubmittedValues,
            configurationRevision))
    };

    private static object AvailablePayload(
        bool includeEvidence = false,
        bool includeSubmittedRow = false,
        bool emptySubmittedValues = false,
        string configurationRevision = "dev-source-v2") => new
    {
        version = 1,
        availability = "Available",
        code = "REPORT_AVAILABLE",
        generatedAtUtc = DateTimeOffset.Parse("2026-12-14T04:00:10Z"),
        data = new
        {
            storeId = "c79a79b7-safe-test-store",
            configurationRevision,
            populationReference = "pitx-dev-safe-population",
            cutoffUtc = DateTimeOffset.Parse("2026-12-14T04:00:00Z"),
            monitoring = new { availability = "Available", processState = "Running", observedAtUtc = DateTimeOffset.Parse("2026-12-14T03:59:59Z"), stale = false, sourceState = "CatchingUp", outboundState = "Disabled" },
            coverage = new[]
            {
                new
                {
                    streamId = StreamId,
                    source = new { sourceInstanceId = SourceInstanceId, sitePosServerId = SitePosServerId, fiscalIdentityId = FiscalIdentityId, currencyCode = "PHP" },
                    acquiredSequence = 18L,
                    highWater = 18L,
                    completedThrough = 18L,
                    observedAtUtc = DateTimeOffset.Parse("2026-12-14T03:59:59Z"),
                    state = "Current",
                    stale = false,
                    retainedContiguous = true,
                    currentBoundedCoverage = true,
                    limitation = "Current retained bounded coverage."
                }
            },
            summary = new { totalMatchingRecords = includeSubmittedRow ? 1L : 0L, primaryStates = PrimaryStates(includeSubmittedRow), recordsWithReceipt = 0L, recordsWithFinalAcceptance = 0L },
            offset = 0,
            limit = 50,
            hasMore = false,
            rows = includeSubmittedRow ? SubmittedRows(emptySubmittedValues) : Array.Empty<object>(),
            history = EvidenceHistory(includeEvidence),
            limitation = "Read-only retained evidence."
        }
    };

    private static object[] SubmittedRows(bool emptySubmittedValues = false) =>
    [
        new
        {
            eventId = Guid.Parse("55000000-0000-4000-8000-000000000020"),
            deliveryId = Guid.Parse("55000000-0000-4000-8000-000000000021"),
            streamId = StreamId,
            sourceSequence = 18L,
            operation = "SALES_INVOICE_ISSUED",
            sourceEventReference = "event-18",
            documentId = Guid.Parse("55000000-0000-4000-8000-000000000022"),
            invoiceNumber = "SI-00000000000018",
            businessDate = "2026-12-10",
            fiscalNumberAssignedAtUtc = "2026-12-10T10:11:12Z",
            sourceEffectiveAtUtc = "2026-12-10T10:12:13Z",
            invoiceTimestampProvenance = "RETAINED_SOURCE_FACT",
            terminalId = TerminalId,
            currency = "PHP",
            sourcePaymentChannel = "WEBPAY",
            sourcePayable = new { name = "NET_PAYABLE", amount = "50.00", currency = "PHP", minorUnitScale = 2, amountMinorUnits = 5000L, mappingVersion = "pitx-v1", sourceTotalId = Guid.Parse("55000000-0000-4000-8000-000000000023") },
            sourcePayableUnavailableReason = (string?)null,
            state = "Accepted",
            ledgerState = "FinallyAccepted",
            acquisitionState = "Acquired",
            sourceEligibility = "Eligible",
            hasReceipt = true,
            receiptReference = "receipt-safe-18",
            hasFinalAcceptance = true,
            finalEvidenceReference = "final-safe-18",
            evidenceUnavailableReason = (string?)null,
            submittedValues = emptySubmittedValues
                ? Array.Empty<object>()
                : new object[] {
                new { name = "GROSS_AMOUNT", amount = "50.00", currency = "PHP", minorUnitScale = 2, amountMinorUnits = 5000L, mappingVersion = "pitx-v1", sourceTotalId = (Guid?)Guid.Parse("55000000-0000-4000-8000-000000000024") },
                new { name = "DISCOUNT_AMOUNT", amount = "0.00", currency = "PHP", minorUnitScale = 2, amountMinorUnits = 0L, mappingVersion = "pitx-v1", sourceTotalId = (Guid?)null }
            },
            submissionAttempts = 1L,
            observationAttempts = 1L,
            lastSubmittedAtUtc = "2026-12-10T10:13:00Z",
            acknowledgedAtUtc = "2026-12-10T10:13:01Z",
            lastObservedAtUtc = "2026-12-10T10:14:00Z",
            acceptedAtUtc = "2026-12-10T10:14:00Z",
            blockers = Array.Empty<string>(),
            exceptions = Array.Empty<string>(),
            sourceFacts = SourceFacts(),
            financialComparisons = FinancialComparisons()
        }
    ];

    private static object SourceFacts() => new
    {
        binding = SourceBinding(),
        canonicalFinancial = new
        {
            amounts = new[]
            {
                new { name = "LINE_GROSS_AMOUNT", amountMinorUnits = 4464L, currency = "PHP" },
                new { name = "VAT_AMOUNT", amountMinorUnits = 0L, currency = "PHP" }
            },
            taxes = Array.Empty<object>(),
            totals = Array.Empty<object>(),
            entitlementType = "PWD",
            benefitClassification = "pwd_discount",
            vatTreatment = "VAT_INCLUSIVE_NO_EXEMPTION",
            unavailableReason = (string?)null
        },
        completionChannel = new
        {
            value = "ASSISTED_PAYMENT_TERMINAL",
            state = "Available",
            provenance = "reference_context.completion_channel",
            reason = (string?)null
        },
        requestOrigin = new
        {
            value = "OPERATOR_CONSOLE",
            state = "Available",
            provenance = "reference_context.request_origin",
            reason = (string?)null
        },
        legacyStatutorySourcePaymentChannel = "OPERATOR_CONSOLE",
        supplementState = "Conflict",
        supplementReason = "ISSUED_INVOICE_FINANCIAL_CONFLICT",
        supplement = new
        {
            binding = SourceBinding(),
            recordedAtUtc = "2026-12-10T10:15:00Z",
            evidenceReference = "retained-issued-invoice-safe-18",
            evidenceSha256 = "ABCDEF18",
            completionChannel = new { value = "ASSISTED_PAYMENT_TERMINAL", state = "Available", provenance = "retained.reference_context.completion_channel", reason = (string?)null },
            requestOrigin = new { value = "OPERATOR_CONSOLE", state = "Available", provenance = "retained.reference_context.request_origin", reason = (string?)null },
            issuedInvoice = new
            {
                invoiceNumber = "SI-00000000000018",
                businessDate = "2026-12-10",
                issuedAtUtc = "2026-12-10T10:11:12Z",
                timestampProvenance = "PERSISTED_ORIGINAL_ELECTRONIC_JOURNAL",
                amounts = new[] { new { name = "VAT_AMOUNT", amountMinorUnits = 536L, currency = "PHP" } },
                evidenceReference = "retained-issued-invoice-safe-18",
                evidenceSha256 = "ABCDEF18"
            }
        }
    };

    private static object SourceBinding() => new
    {
        storeId = "c79a79b7-safe-test-store",
        eventId = Guid.Parse("55000000-0000-4000-8000-000000000020"),
        deliveryId = Guid.Parse("55000000-0000-4000-8000-000000000021"),
        streamId = StreamId,
        sourceSequence = 18L,
        documentId = Guid.Parse("55000000-0000-4000-8000-000000000022"),
        source = new
        {
            sourceInstanceId = SourceInstanceId,
            sitePosServerId = SitePosServerId,
            fiscalIdentityId = FiscalIdentityId,
            currencyCode = "PHP"
        },
        normalizationFingerprint = "normalization-safe-18"
    };

    private static object[] FinancialComparisons() =>
    [
        new
        {
            name = "ISSUED_INVOICE_VAT_VS_AS_SUBMITTED_VAT",
            state = "Conflict",
            leftView = "IssuedInvoice",
            rightView = "AsSubmitted",
            leftMinorUnits = 536L,
            rightMinorUnits = 0L,
            currency = "PHP",
            reason = "RECORDED_VALUES_DIFFER"
        }
    ];

    private static IReadOnlyDictionary<string, long> PrimaryStates(bool includeSubmittedRow) =>
        ManagementPitxSubmissionReportingValues.SupportedStates.ToDictionary(
            state => state,
            state => includeSubmittedRow && string.Equals(state, "Accepted", StringComparison.Ordinal) ? 1L : 0L,
            StringComparer.Ordinal);

    private static object? EvidenceHistory(bool includeEvidence) => includeEvidence
        ? new
        {
            eventId = Guid.Parse("55000000-0000-4000-8000-000000000010"),
            deliveryId = Guid.Parse("55000000-0000-4000-8000-000000000011"),
            attemptOffset = 0,
            controlOffset = 0,
            limit = 100,
            hasMoreAttempts = false,
            hasMoreControls = false,
            attempts = Array.Empty<object>(),
            controls = Array.Empty<object>(),
            evidenceDetails = new
            {
                submittedTransactionId = "transaction-safe-18",
                submittedTimestamp = new { value = "2026-12-10T10:13:00Z", basis = "RetainedSubmittedTimestamp", timeZone = "UTC" },
                submittedChecksum = new { algorithm = "SHA-256", value = "TRANSACTION-CHECKSUM", basis = "transaction" },
                submittedEnvelopeChecksum = new { algorithm = "SHA-256", value = "ENVELOPE-CHECKSUM", basis = "submitted-envelope" },
                receipt = (object?)null,
                final = new
                {
                    transactionId = "transaction-safe-18",
                    statusCode = "ACCEPTED",
                    registrationReference = "final-safe-18",
                    businessDate = "2026-12-10",
                    amount = (object?)null,
                    observedAtUtc = "2026-12-10T10:14:00Z",
                    evidenceReference = "final-evidence-safe-18",
                    ruleVersion = "pitx-v1",
                    validationStatus = "VALID",
                    jobStatus = "COMPLETED",
                    isVoided = false,
                    isVoidedPresent = true,
                    httpStatus = 200,
                    success = true
                }
            },
            sourceFacts = SourceFacts(),
            financialComparisons = FinancialComparisons()
        }
        : null;

    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return callback(request);
        }
    }

    private sealed class DelayedJsonContent(object payload, TimeSpan delay) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        private readonly TaskCompletionSource _bodyReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BodyReadStarted => _bodyReadStarted.Task;

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new DelayedReadStream(_bytes, delay, _bodyReadStarted));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new DelayedReadStream(_bytes, delay, _bodyReadStarted));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            WriteAsync(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken) =>
            WriteAsync(stream, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        private async Task WriteAsync(Stream stream, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            await stream.WriteAsync(_bytes, cancellationToken);
        }
    }

    private sealed class DelayedReadStream(
        byte[] bytes,
        TimeSpan delay,
        TaskCompletionSource bodyReadStarted) : Stream
    {
        private int _offset;
        private bool _delayed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!_delayed)
            {
                _delayed = true;
                bodyReadStarted.TrySetResult();
                await Task.Delay(delay, cancellationToken);
            }

            var count = Math.Min(buffer.Length, bytes.Length - _offset);
            if (count == 0)
            {
                return 0;
            }

            bytes.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            var read = await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FixedActorAccessor : IIdentityAdministrationActorAccessor
    {
        public IdentityAdministrationActor? Current { get; } =
            new(Guid.Parse("55000000-0000-4000-8000-000000000030"), Guid.Parse("55000000-0000-4000-8000-000000000031"));
    }

    private sealed class AuthorizedSiteRepository : IManagementPitxSubmissionAuthorizationRepository
    {
        public Task<ManagementPitxSubmissionAuthorizationResult> ResolveSitesAsync(
            ManagementPitxSubmissionActor actor,
            string permission,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ManagementPitxSubmissionAuthorizationResult(
                ManagementPitxSubmissionAuthorizationStatus.Resolved,
                [new ManagementPitxSubmissionSite(
                    SiteId,
                    "PITX Level 3",
                    Guid.Parse("55000000-0000-4000-8000-000000000032"),
                    "PITX")]));

        public Task RecordAuditAsync(
            ManagementPitxSubmissionAuditRecord record,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TemporarySecret : IDisposable
    {
        public TemporarySecret(string value)
        {
            Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"exitpass-pitx-report-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            Path = System.IO.Path.Combine(Root, "report.key");
            File.WriteAllText(Path, value);
        }

        public string Root { get; }
        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
