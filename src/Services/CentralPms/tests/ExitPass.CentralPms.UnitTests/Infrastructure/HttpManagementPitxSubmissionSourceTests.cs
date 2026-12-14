using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ExitPass.CentralPms.Application.ManagementPlatform;
using ExitPass.CentralPms.Infrastructure.ManagementPlatform;
using FluentAssertions;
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
        root.GetProperty("attemptOffset").GetInt32().Should().Be(7);
        root.GetProperty("controlOffset").GetInt32().Should().Be(7);
        var lowerBody = body!.ToLowerInvariant();
        lowerBody.Should().NotContain("actor");
        lowerBody.Should().NotContain("userid");
        lowerBody.Should().NotContain("storepath");
        lowerBody.Should().NotContain("populationreference");
        body.Should().NotContain("report-key-test-value");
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

    private static HttpManagementPitxSubmissionSource Source(DelegateHandler handler, TemporarySecret secret) =>
        new(new HttpClient(handler), Options(secret));

    private static ManagementPitxSubmissionReportingOptions Options(TemporarySecret secret) => new()
    {
        Enabled = true,
        EnvironmentName = "DEV",
        ServiceIdentityId = ServiceIdentityId,
        SecretMountRoot = secret.Root,
        TimeoutSeconds = 10,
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

    private static HttpResponseMessage AvailableResponse(bool includeEvidence = false) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            version = 1,
            availability = "Available",
            code = "REPORT_AVAILABLE",
            generatedAtUtc = DateTimeOffset.Parse("2026-12-14T04:00:10Z"),
            data = new
            {
                storeId = "c79a79b7-safe-test-store",
                configurationRevision = "dev-source-v2",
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
                summary = new { totalMatchingRecords = 0L, primaryStates = new Dictionary<string, long>(), recordsWithReceipt = 0L, recordsWithFinalAcceptance = 0L },
                offset = 0,
                limit = 50,
                hasMore = false,
                rows = Array.Empty<object>(),
                history = EvidenceHistory(includeEvidence),
                limitation = "Read-only retained evidence."
            }
        })
    };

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
            }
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
