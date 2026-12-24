using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ExitPass.CentralPms.Application.ManagementPlatform;
using Microsoft.Extensions.DependencyInjection;

namespace ExitPass.CentralPms.Infrastructure.ManagementPlatform;

/// <summary>
/// Calls the authenticated, read-only PITX submission-report host endpoint.
/// </summary>
/// <remarks>
/// ExitPass v1.3 owner-authorized feature extension: PITX Submission Report. No confirmed BRD or SDD
/// section governs this extension, so this source intentionally does not invent a section reference.
///
/// Authority boundary: this client sends only a configured source tuple. It cannot supply a human actor,
/// middleware population, store path, grant, or control command. Redirects, cookies, and proxy use are disabled.
/// </remarks>
public sealed class HttpManagementPitxSubmissionSource(
    HttpClient httpClient,
    ManagementPitxSubmissionReportingOptions options) : IManagementPitxSubmissionSource
{
    private const string ApiKeyHeader = "X-ExitPass-Pitx-Report-Key";
    private const string ServiceIdentityHeader = "X-ExitPass-Service-Identity";
    private const long MaximumResponseBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public async Task<ManagementPitxSubmissionSourceResult> ReadAsync(
        Guid siteId,
        ManagementPitxSubmissionSourceRequest request,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var endpoint = options.Endpoints.SingleOrDefault(candidate => candidate.SiteId == siteId);
        if (endpoint is null || !BindingMatches(endpoint, request))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_BINDING_INVALID");
        }

        var apiKey = ReadApiKey(endpoint.ApiKeyFile, options.SecretMountRoot);
        var baseUri = new Uri(endpoint.BaseUrl, UriKind.Absolute);
        using var outbound = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(baseUri, "/v1/operations/submission-report/query"))
        {
            Content = JsonContent.Create(
                new SubmissionReportWireRequest(
                    1,
                    request.SourceInstanceId,
                    request.SitePosServerId,
                    request.FiscalIdentityId,
                    request.StreamId,
                    request.Currency,
                    request.FromBusinessDate,
                    request.ThroughBusinessDate,
                    request.TerminalId,
                    // The active revision is checked locally and on the response population. The UI exposes no retained-record revision filter.
                    null,
                    request.State,
                    request.Search,
                    request.InvoiceNumber,
                    request.DeliveryId,
                    request.Limit,
                    request.Offset,
                    request.HistoryLimit,
                    request.HistoryOffset,
                    request.HistoryOffset,
                    options.ObservationStaleAfterSeconds),
                options: JsonOptions)
        };
        outbound.Headers.TryAddWithoutValidation(ServiceIdentityHeader, options.ServiceIdentityId.ToString("D"));
        outbound.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey);
        outbound.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString("D"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        var operationToken = deadline.Token;

        try
        {
            using var response = await httpClient.SendAsync(
                outbound,
                HttpCompletionOption.ResponseHeadersRead,
                operationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new ManagementPitxSubmissionSourceResult(
                    response.StatusCode switch
                    {
                        System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => ManagementPitxSubmissionSourceAvailability.Forbidden,
                        System.Net.HttpStatusCode.BadRequest => ManagementPitxSubmissionSourceAvailability.InvalidRequest,
                        System.Net.HttpStatusCode.NotFound => ManagementPitxSubmissionSourceAvailability.NotFound,
                        _ => ManagementPitxSubmissionSourceAvailability.Unavailable
                    },
                    "PITX_SUBMISSION_REPORT_HOST_REJECTED",
                    DateTimeOffset.UtcNow,
                    null);
            }

            if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            {
                throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_TOO_LARGE");
            }

            var body = await ReadBoundedResponseBodyAsync(response.Content, operationToken).ConfigureAwait(false);
            await using var bodyStream = new MemoryStream(body, writable: false);
            var wire = await JsonSerializer.DeserializeAsync<SubmissionReportWireResult>(bodyStream, JsonOptions, operationToken)
                .ConfigureAwait(false);
            if (wire is null || wire.Version != 1 || !SafeCode(wire.Code))
            {
                throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_INVALID");
            }

            return Map(wire, endpoint);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_HOST_UNAVAILABLE", ex);
        }
        catch (ManagementPitxSubmissionSourceUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or NotSupportedException)
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_HOST_UNAVAILABLE", ex);
        }
    }

    private static ManagementPitxSubmissionSourceResult Map(
        SubmissionReportWireResult wire,
        ManagementPitxSubmissionReportingEndpointOptions endpoint)
    {
        var availability = wire.Availability switch
        {
            "Available" => ManagementPitxSubmissionSourceAvailability.Available,
            "Unavailable" => ManagementPitxSubmissionSourceAvailability.Unavailable,
            "Forbidden" => ManagementPitxSubmissionSourceAvailability.Forbidden,
            "InvalidRequest" => ManagementPitxSubmissionSourceAvailability.InvalidRequest,
            "NotFound" => ManagementPitxSubmissionSourceAvailability.NotFound,
            _ => throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_AVAILABILITY_INVALID")
        };

        if (availability != ManagementPitxSubmissionSourceAvailability.Available)
        {
            return new ManagementPitxSubmissionSourceResult(availability, wire.Code, wire.GeneratedAtUtc, null);
        }

        var data = wire.Data ?? throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_DATA_MISSING");
        if (string.IsNullOrWhiteSpace(data.StoreId) || string.IsNullOrWhiteSpace(data.PopulationReference) ||
            !string.Equals(data.ConfigurationRevision, endpoint.ConfigurationRevision, StringComparison.Ordinal))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_POPULATION_MISMATCH");
        }

        var coverage = data.Coverage.Select(item => new ManagementPitxSubmissionCoverage(
            item.StreamId,
            item.Source.SourceInstanceId,
            item.Source.SitePosServerId,
            item.Source.FiscalIdentityId,
            item.Source.CurrencyCode,
            item.AcquiredSequence,
            item.HighWater,
            item.CompletedThrough,
            item.ObservedAtUtc,
            item.State,
            item.Stale,
            item.RetainedContiguous,
            item.CurrentBoundedCoverage,
            item.Limitation)).ToArray();
        var rows = data.Rows.Select(MapRow).ToArray();
        var history = data.History is null ? null : new ManagementPitxSubmissionHistory(
            data.History.EventId,
            data.History.DeliveryId,
            data.History.AttemptOffset,
            data.History.Limit,
            data.History.HasMoreAttempts,
            data.History.HasMoreControls,
            data.History.Attempts.Select(attempt => new ManagementPitxSubmissionAttempt(
                attempt.AttemptId,
                attempt.DeliveryId,
                attempt.Operation,
                attempt.Ordinal,
                attempt.CorrelationId,
                attempt.StartedAtUtc,
                attempt.CompletedAtUtc,
                attempt.Outcome,
                attempt.AcknowledgmentReference,
                attempt.ExternalStatus,
                attempt.SafeError)).ToArray(),
            data.History.Controls.Select(control => new ManagementPitxSubmissionControl(
                control.ChangeId,
                control.Kind,
                control.ConfigurationRevision,
                control.AtUtc,
                control.Reason,
                control.ApprovalReference,
                control.Applicability,
                control.PriorState,
                control.ProposedState,
                control.EvidenceReference)).ToArray(),
            MapEvidence(data.History.EvidenceDetails),
            MapSourceFacts(data.History.SourceFacts),
            MapFinancialComparisons(data.History.FinancialComparisons));

        return new ManagementPitxSubmissionSourceResult(
            availability,
            wire.Code,
            wire.GeneratedAtUtc,
            new ManagementPitxSubmissionSourceData(
                data.CutoffUtc,
                new ManagementPitxSubmissionMonitoring(
                    data.Monitoring.Availability,
                    data.Monitoring.ProcessState,
                    data.Monitoring.ObservedAtUtc,
                    data.Monitoring.Stale,
                    data.Monitoring.SourceState,
                    data.Monitoring.OutboundState),
                coverage,
                new ManagementPitxSubmissionSummary(
                    data.Summary.TotalMatchingRecords,
                    data.Summary.PrimaryStates,
                    data.Summary.RecordsWithReceipt,
                    data.Summary.RecordsWithFinalAcceptance),
                data.Offset,
                data.Limit,
                data.HasMore,
                rows,
                history,
                data.Limitation));
    }

    private static ManagementPitxSubmissionRow MapRow(SubmissionReportWireRow row) =>
        new(
            row.EventId,
            row.DeliveryId,
            row.StreamId,
            row.SourceSequence,
            row.Operation,
            row.SourceEventReference,
            row.DocumentId,
            row.InvoiceNumber,
            row.BusinessDate,
            row.FiscalNumberAssignedAtUtc,
            row.SourceEffectiveAtUtc,
            row.InvoiceTimestampProvenance,
            row.TerminalId,
            row.Currency,
            row.SourcePaymentChannel,
            MapAmount(row.SourcePayable),
            row.SourcePayableUnavailableReason,
            row.State,
            row.LedgerState,
            row.AcquisitionState,
            row.SourceEligibility,
            row.HasReceipt,
            row.ReceiptReference,
            row.HasFinalAcceptance,
            row.FinalEvidenceReference,
            row.EvidenceUnavailableReason,
            MapAmounts(row.SubmittedValues),
            row.SubmissionAttempts,
            row.ObservationAttempts,
            row.LastSubmittedAtUtc,
            row.AcknowledgedAtUtc,
            row.LastObservedAtUtc,
            row.AcceptedAtUtc,
            row.Blockers,
            row.Exceptions,
            MapSourceFacts(row.SourceFacts),
            MapFinancialComparisons(row.FinancialComparisons));

    private static ManagementPitxSubmissionAmount? MapAmount(SubmissionReportWireAmount? amount) =>
        amount is null
            ? null
            : new ManagementPitxSubmissionAmount(
                amount.Name,
                amount.Amount,
                amount.Currency,
                amount.MinorUnitScale,
                amount.AmountMinorUnits,
                amount.MappingVersion,
                amount.SourceTotalId);

    private static async Task<byte[]> ReadBoundedResponseBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffered = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await source.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffered.Length > MaximumResponseBytes - read)
            {
                throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_TOO_LARGE");
            }

            await buffered.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return buffered.ToArray();
    }

    private static IReadOnlyList<ManagementPitxSubmissionAmount> MapAmounts(
        IReadOnlyList<SubmissionReportWireAmount>? amounts)
    {
        if (amounts is null || amounts.Any(amount => amount is null))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_INVALID");
        }

        return amounts.Select(amount => MapAmount(amount)!).ToArray();
    }

    private static ManagementPitxSubmissionSourceFacts? MapSourceFacts(SubmissionReportWireSourceFacts? facts) =>
        facts is null
            ? null
            : new ManagementPitxSubmissionSourceFacts(
                MapSourceBinding(facts.Binding),
                MapCanonicalFinancial(facts.CanonicalFinancial),
                MapChannelFact(facts.CompletionChannel),
                MapChannelFact(facts.RequestOrigin),
                facts.LegacyStatutorySourcePaymentChannel,
                facts.SupplementState,
                facts.SupplementReason,
                MapSourceEvidence(facts.Supplement));

    private static ManagementPitxSubmissionChannelFact MapChannelFact(SubmissionReportWireChannelFact? fact) =>
        fact is null
            ? throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_INVALID")
            : new ManagementPitxSubmissionChannelFact(fact.Value, fact.State, fact.Provenance, fact.Reason);

    private static ManagementPitxSubmissionSourceBinding? MapSourceBinding(SubmissionReportWireSourceBinding? binding) =>
        binding is null
            ? null
            : new ManagementPitxSubmissionSourceBinding(
                binding.StoreId,
                binding.EventId,
                binding.DeliveryId,
                binding.StreamId,
                binding.SourceSequence,
                binding.DocumentId,
                new ManagementPitxSubmissionSourceScope(
                    binding.Source.SourceInstanceId,
                    binding.Source.SitePosServerId,
                    binding.Source.FiscalIdentityId,
                    binding.Source.CurrencyCode),
                binding.NormalizationFingerprint);

    private static ManagementPitxSubmissionCanonicalFinancial? MapCanonicalFinancial(
        SubmissionReportWireCanonicalFinancial? financial) =>
        financial is null
            ? null
            : new ManagementPitxSubmissionCanonicalFinancial(
                MapSourceAmounts(financial.Amounts),
                RequireItems(financial.Taxes).Select(tax => new ManagementPitxSubmissionTaxFact(
                    tax.TypeId,
                    tax.ClassificationId,
                    tax.Classification,
                    tax.Rate,
                    tax.BasisMinorUnits,
                    tax.AmountMinorUnits,
                    tax.Currency)).ToArray(),
                RequireItems(financial.Totals).Select(total => new ManagementPitxSubmissionTotalFact(
                    total.TypeId,
                    total.TypeKey,
                    total.AmountMinorUnits,
                    total.Currency)).ToArray(),
                financial.EntitlementType,
                financial.BenefitClassification,
                financial.VatTreatment,
                financial.UnavailableReason);

    private static ManagementPitxSubmissionSourceEvidence? MapSourceEvidence(
        SubmissionReportWireSourceEvidence? evidence)
    {
        if (evidence is null)
        {
            return null;
        }

        var binding = MapSourceBinding(evidence.Binding) ??
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_INVALID");
        return new ManagementPitxSubmissionSourceEvidence(
            binding,
            evidence.RecordedAtUtc,
            evidence.EvidenceReference,
            evidence.EvidenceSha256,
            evidence.CompletionChannel is null ? null : MapChannelFact(evidence.CompletionChannel),
            evidence.RequestOrigin is null ? null : MapChannelFact(evidence.RequestOrigin),
            evidence.IssuedInvoice is null ? null : new ManagementPitxSubmissionIssuedInvoice(
                evidence.IssuedInvoice.InvoiceNumber,
                evidence.IssuedInvoice.BusinessDate,
                evidence.IssuedInvoice.IssuedAtUtc,
                evidence.IssuedInvoice.TimestampProvenance,
                MapSourceAmounts(evidence.IssuedInvoice.Amounts),
                evidence.IssuedInvoice.EvidenceReference,
                evidence.IssuedInvoice.EvidenceSha256));
    }

    private static IReadOnlyList<ManagementPitxSubmissionSourceAmount> MapSourceAmounts(
        IReadOnlyList<SubmissionReportWireSourceAmount>? amounts) =>
        RequireItems(amounts).Select(amount => new ManagementPitxSubmissionSourceAmount(
            amount.Name,
            amount.AmountMinorUnits,
            amount.Currency)).ToArray();

    private static IReadOnlyList<ManagementPitxSubmissionFinancialComparison> MapFinancialComparisons(
        IReadOnlyList<SubmissionReportWireFinancialComparison>? comparisons) =>
        comparisons is null
            ? []
            : RequireItems(comparisons).Select(comparison => new ManagementPitxSubmissionFinancialComparison(
                comparison.Name,
                comparison.State,
                comparison.LeftView,
                comparison.RightView,
                comparison.LeftMinorUnits,
                comparison.RightMinorUnits,
                comparison.Currency,
                comparison.Reason)).ToArray();

    private static IReadOnlyList<T> RequireItems<T>(IReadOnlyList<T>? items) where T : class
    {
        if (items is null || items.Any(item => item is null))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_RESPONSE_INVALID");
        }

        return items;
    }

    private static ManagementPitxSubmissionEvidenceDetails? MapEvidence(SubmissionReportWireEvidenceDetails? details) =>
        details is null
            ? null
            : new ManagementPitxSubmissionEvidenceDetails(
                details.SubmittedTransactionId,
                details.SubmittedTimestamp is null ? null : new ManagementPitxSubmissionTimestamp(details.SubmittedTimestamp.Value, details.SubmittedTimestamp.Basis, details.SubmittedTimestamp.TimeZone),
                details.SubmittedChecksum is null ? null : new ManagementPitxSubmissionChecksum(details.SubmittedChecksum.Algorithm, details.SubmittedChecksum.Value, details.SubmittedChecksum.Basis),
                MapProviderFacts(details.Receipt),
                MapProviderFacts(details.Final),
                details.SubmittedEnvelopeChecksum is null ? null : new ManagementPitxSubmissionChecksum(details.SubmittedEnvelopeChecksum.Algorithm, details.SubmittedEnvelopeChecksum.Value, details.SubmittedEnvelopeChecksum.Basis));

    private static ManagementPitxSubmissionProviderFacts? MapProviderFacts(SubmissionReportWireProviderFacts? facts) =>
        facts is null
            ? null
            : new ManagementPitxSubmissionProviderFacts(
                facts.TransactionId,
                facts.StatusCode,
                facts.RegistrationReference,
                facts.BusinessDate,
                MapAmount(facts.Amount),
                facts.ObservedAtUtc,
                facts.EvidenceReference,
                facts.RuleVersion,
                facts.ValidationStatus,
                facts.JobStatus,
                facts.IsVoided,
                facts.IsVoidedPresent,
                facts.HttpStatus,
                facts.Success);

    private static bool BindingMatches(
        ManagementPitxSubmissionReportingEndpointOptions endpoint,
        ManagementPitxSubmissionSourceRequest request) =>
        endpoint.SourceInstanceId == request.SourceInstanceId &&
        endpoint.SitePosServerId == request.SitePosServerId &&
        endpoint.FiscalIdentityId == request.FiscalIdentityId &&
        endpoint.StreamId == request.StreamId &&
        string.Equals(endpoint.Currency.Trim(), request.Currency, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(endpoint.ConfigurationRevision.Trim(), request.ConfigurationRevision, StringComparison.Ordinal);

    private static string ReadApiKey(string apiKeyFile, string secretMountRoot)
    {
        if (string.IsNullOrWhiteSpace(apiKeyFile) || string.IsNullOrWhiteSpace(secretMountRoot) ||
            !Path.IsPathFullyQualified(apiKeyFile) || !Path.IsPathFullyQualified(secretMountRoot))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_CREDENTIAL_REFERENCE_INVALID");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(secretMountRoot));
        var path = Path.GetFullPath(apiKeyFile);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_CREDENTIAL_REFERENCE_INVALID");
        }

        var value = File.ReadAllText(path).Trim();
        return string.IsNullOrWhiteSpace(value)
            ? throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_CREDENTIAL_EMPTY")
            : value;
    }

    private static bool SafeCode(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 100 && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var result = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        result.Converters.Add(new JsonStringEnumConverter());
        return result;
    }

    private sealed record SubmissionReportWireRequest(
        int Version,
        Guid SourceInstanceId,
        Guid SitePosServerId,
        Guid FiscalIdentityId,
        Guid StreamId,
        string Currency,
        DateOnly? FromBusinessDate,
        DateOnly? ThroughBusinessDate,
        Guid? TerminalId,
        [property: JsonPropertyName("configurationRevision")] string? RecordConfigurationRevision,
        string? State,
        string? Search,
        string? InvoiceNumber,
        Guid? DeliveryId,
        int Limit,
        int Offset,
        int HistoryLimit,
        int AttemptOffset,
        int ControlOffset,
        int ObservationStaleAfterSeconds);

    private sealed record SubmissionReportWireResult(
        int Version,
        string Availability,
        string Code,
        DateTimeOffset GeneratedAtUtc,
        SubmissionReportWireData? Data);

    private sealed record SubmissionReportWireData(
        string StoreId,
        string ConfigurationRevision,
        string PopulationReference,
        DateTimeOffset CutoffUtc,
        SubmissionReportWireMonitoring Monitoring,
        IReadOnlyList<SubmissionReportWireCoverage> Coverage,
        SubmissionReportWireSummary Summary,
        int Offset,
        int Limit,
        bool HasMore,
        IReadOnlyList<SubmissionReportWireRow> Rows,
        SubmissionReportWireHistory? History,
        string Limitation);

    private sealed record SubmissionReportWireMonitoring(
        string Availability,
        string? ProcessState,
        DateTimeOffset? ObservedAtUtc,
        bool Stale,
        string? SourceState,
        string? OutboundState);

    private sealed record SubmissionReportWireSource(
        Guid SourceInstanceId,
        Guid SitePosServerId,
        Guid FiscalIdentityId,
        string CurrencyCode);

    private sealed record SubmissionReportWireCoverage(
        Guid StreamId,
        SubmissionReportWireSource Source,
        long? AcquiredSequence,
        long? HighWater,
        long? CompletedThrough,
        DateTimeOffset? ObservedAtUtc,
        string State,
        bool Stale,
        bool RetainedContiguous,
        bool CurrentBoundedCoverage,
        string Limitation);

    private sealed record SubmissionReportWireSummary(
        long TotalMatchingRecords,
        IReadOnlyDictionary<string, long> PrimaryStates,
        long RecordsWithReceipt,
        long RecordsWithFinalAcceptance);

    private sealed record SubmissionReportWireAmount(
        string Name,
        string Amount,
        string Currency,
        int MinorUnitScale,
        long AmountMinorUnits,
        string? MappingVersion,
        Guid? SourceTotalId);

    private sealed record SubmissionReportWireSourceAmount(
        string Name,
        long AmountMinorUnits,
        string Currency);

    private sealed record SubmissionReportWireChannelFact(
        string? Value,
        string State,
        string Provenance,
        string? Reason);

    private sealed record SubmissionReportWireSourceBinding(
        string StoreId,
        Guid EventId,
        Guid? DeliveryId,
        Guid StreamId,
        long SourceSequence,
        Guid DocumentId,
        SubmissionReportWireSource Source,
        string NormalizationFingerprint);

    private sealed record SubmissionReportWireTaxFact(
        Guid TypeId,
        Guid ClassificationId,
        string? Classification,
        decimal? Rate,
        long BasisMinorUnits,
        long AmountMinorUnits,
        string Currency);

    private sealed record SubmissionReportWireTotalFact(
        Guid TypeId,
        string? TypeKey,
        long AmountMinorUnits,
        string Currency);

    private sealed record SubmissionReportWireCanonicalFinancial(
        IReadOnlyList<SubmissionReportWireSourceAmount> Amounts,
        IReadOnlyList<SubmissionReportWireTaxFact> Taxes,
        IReadOnlyList<SubmissionReportWireTotalFact> Totals,
        string? EntitlementType,
        string? BenefitClassification,
        string? VatTreatment,
        string? UnavailableReason);

    private sealed record SubmissionReportWireIssuedInvoice(
        string InvoiceNumber,
        DateOnly? BusinessDate,
        DateTimeOffset? IssuedAtUtc,
        string TimestampProvenance,
        IReadOnlyList<SubmissionReportWireSourceAmount> Amounts,
        string EvidenceReference,
        string EvidenceSha256);

    private sealed record SubmissionReportWireSourceEvidence(
        SubmissionReportWireSourceBinding Binding,
        DateTimeOffset RecordedAtUtc,
        string EvidenceReference,
        string EvidenceSha256,
        SubmissionReportWireChannelFact? CompletionChannel,
        SubmissionReportWireChannelFact? RequestOrigin,
        SubmissionReportWireIssuedInvoice? IssuedInvoice);

    private sealed record SubmissionReportWireSourceFacts(
        SubmissionReportWireSourceBinding? Binding,
        SubmissionReportWireCanonicalFinancial? CanonicalFinancial,
        SubmissionReportWireChannelFact CompletionChannel,
        SubmissionReportWireChannelFact RequestOrigin,
        string? LegacyStatutorySourcePaymentChannel,
        string SupplementState,
        string? SupplementReason,
        SubmissionReportWireSourceEvidence? Supplement);

    private sealed record SubmissionReportWireFinancialComparison(
        string Name,
        string State,
        string LeftView,
        string RightView,
        long? LeftMinorUnits,
        long? RightMinorUnits,
        string? Currency,
        string? Reason);

    private sealed record SubmissionReportWireRow(
        Guid EventId,
        Guid? DeliveryId,
        Guid StreamId,
        long SourceSequence,
        string Operation,
        string? SourceEventReference,
        Guid? DocumentId,
        string? InvoiceNumber,
        DateOnly? BusinessDate,
        DateTimeOffset? FiscalNumberAssignedAtUtc,
        DateTimeOffset? SourceEffectiveAtUtc,
        string InvoiceTimestampProvenance,
        Guid? TerminalId,
        string Currency,
        string? SourcePaymentChannel,
        SubmissionReportWireAmount? SourcePayable,
        string? SourcePayableUnavailableReason,
        string State,
        string? LedgerState,
        string AcquisitionState,
        string SourceEligibility,
        bool HasReceipt,
        string? ReceiptReference,
        bool HasFinalAcceptance,
        string? FinalEvidenceReference,
        string? EvidenceUnavailableReason,
        IReadOnlyList<SubmissionReportWireAmount> SubmittedValues,
        long SubmissionAttempts,
        long ObservationAttempts,
        DateTimeOffset? LastSubmittedAtUtc,
        DateTimeOffset? AcknowledgedAtUtc,
        DateTimeOffset? LastObservedAtUtc,
        DateTimeOffset? AcceptedAtUtc,
        IReadOnlyList<string> Blockers,
        IReadOnlyList<string> Exceptions,
        SubmissionReportWireSourceFacts? SourceFacts = null,
        IReadOnlyList<SubmissionReportWireFinancialComparison>? FinancialComparisons = null);

    private sealed record SubmissionReportWireHistory(
        Guid EventId,
        Guid? DeliveryId,
        int AttemptOffset,
        int ControlOffset,
        int Limit,
        bool HasMoreAttempts,
        bool HasMoreControls,
        IReadOnlyList<SubmissionReportWireAttempt> Attempts,
        IReadOnlyList<SubmissionReportWireControl> Controls,
        SubmissionReportWireEvidenceDetails? EvidenceDetails,
        SubmissionReportWireSourceFacts? SourceFacts = null,
        IReadOnlyList<SubmissionReportWireFinancialComparison>? FinancialComparisons = null);

    private sealed record SubmissionReportWireAttempt(
        string AttemptId,
        string DeliveryId,
        string Operation,
        long Ordinal,
        string CorrelationId,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? CompletedAtUtc,
        string Outcome,
        string? AcknowledgmentReference,
        string? ExternalStatus,
        string? SafeError);

    private sealed record SubmissionReportWireControl(
        string ChangeId,
        string Kind,
        string ConfigurationRevision,
        DateTimeOffset AtUtc,
        string Reason,
        string ApprovalReference,
        string Applicability,
        string? PriorState,
        string? ProposedState,
        string? EvidenceReference);

    private sealed record SubmissionReportWireTimestamp(string Value, string Basis, string? TimeZone);
    private sealed record SubmissionReportWireChecksum(string Algorithm, string Value, string Basis);
    private sealed record SubmissionReportWireProviderFacts(
        string? TransactionId,
        string? StatusCode,
        string? RegistrationReference,
        DateOnly? BusinessDate,
        SubmissionReportWireAmount? Amount,
        DateTimeOffset? ObservedAtUtc,
        string EvidenceReference,
        string? RuleVersion,
        string? ValidationStatus,
        string? JobStatus,
        bool? IsVoided,
        bool IsVoidedPresent,
        int? HttpStatus,
        bool? Success);
    private sealed record SubmissionReportWireEvidenceDetails(
        string? SubmittedTransactionId,
        SubmissionReportWireTimestamp? SubmittedTimestamp,
        SubmissionReportWireChecksum? SubmittedChecksum,
        SubmissionReportWireProviderFacts? Receipt,
        SubmissionReportWireProviderFacts? Final,
        SubmissionReportWireChecksum? SubmittedEnvelopeChecksum);
}

public static class ManagementPitxSubmissionReportingRegistration
{
    public static IReadOnlyList<string> Validate(ManagementPitxSubmissionReportingOptions options)
    {
        if (!options.Enabled)
        {
            return [];
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.EnvironmentName) || options.EnvironmentName.Length > 32)
        {
            errors.Add("PITX_SUBMISSION_REPORT_ENVIRONMENT_INVALID");
        }
        if (options.ServiceIdentityId == Guid.Empty)
        {
            errors.Add("PITX_SUBMISSION_REPORT_SERVICE_IDENTITY_INVALID");
        }
        if (options.TimeoutSeconds is < 1 or > 30)
        {
            errors.Add("PITX_SUBMISSION_REPORT_TIMEOUT_INVALID");
        }
        if (options.ObservationStaleAfterSeconds is < 30 or > 3_600)
        {
            errors.Add("PITX_SUBMISSION_REPORT_STALE_THRESHOLD_INVALID");
        }
        if (string.IsNullOrWhiteSpace(options.SecretMountRoot) || !Path.IsPathFullyQualified(options.SecretMountRoot))
        {
            errors.Add("PITX_SUBMISSION_REPORT_SECRET_ROOT_INVALID");
        }
        if (options.Endpoints.Count == 0 || options.Endpoints.GroupBy(endpoint => endpoint.SiteId).Any(group => group.Count() != 1))
        {
            errors.Add("PITX_SUBMISSION_REPORT_ENDPOINTS_INVALID");
        }

        foreach (var endpoint in options.Endpoints)
        {
            if (endpoint.SiteId == Guid.Empty || endpoint.SourceInstanceId == Guid.Empty ||
                endpoint.SitePosServerId == Guid.Empty || endpoint.FiscalIdentityId == Guid.Empty || endpoint.StreamId == Guid.Empty)
            {
                errors.Add("PITX_SUBMISSION_REPORT_SCOPE_INVALID");
            }
            if (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                errors.Add("PITX_SUBMISSION_REPORT_ENDPOINT_URL_INVALID");
            }
            if (endpoint.Currency.Trim().Length != 3 || !endpoint.Currency.Trim().All(char.IsAsciiLetter) ||
                string.IsNullOrWhiteSpace(endpoint.ConfigurationRevision) || endpoint.ConfigurationRevision.Length > 100)
            {
                errors.Add("PITX_SUBMISSION_REPORT_SOURCE_CONFIGURATION_INVALID");
            }
            try
            {
                _ = ReadCredentialPath(endpoint.ApiKeyFile, options.SecretMountRoot);
            }
            catch (ManagementPitxSubmissionSourceUnavailableException)
            {
                errors.Add("PITX_SUBMISSION_REPORT_CREDENTIAL_REFERENCE_INVALID");
            }
        }

        return errors.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static IServiceCollection AddManagementPitxSubmissionReportingHttpClient(
        this IServiceCollection services,
        ManagementPitxSubmissionReportingOptions options)
    {
        services.AddSingleton(options);
        services.AddHttpClient<HttpManagementPitxSubmissionSource>(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            });
        services.AddScoped<IManagementPitxSubmissionSource>(provider =>
            provider.GetRequiredService<HttpManagementPitxSubmissionSource>());
        return services;
    }

    private static string ReadCredentialPath(string apiKeyFile, string secretMountRoot)
    {
        if (string.IsNullOrWhiteSpace(apiKeyFile) || string.IsNullOrWhiteSpace(secretMountRoot) ||
            !Path.IsPathFullyQualified(apiKeyFile) || !Path.IsPathFullyQualified(secretMountRoot))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_CREDENTIAL_REFERENCE_INVALID");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(secretMountRoot));
        var path = Path.GetFullPath(apiKeyFile);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            throw new ManagementPitxSubmissionSourceUnavailableException("PITX_SUBMISSION_REPORT_CREDENTIAL_REFERENCE_INVALID");
        }

        return path;
    }
}
