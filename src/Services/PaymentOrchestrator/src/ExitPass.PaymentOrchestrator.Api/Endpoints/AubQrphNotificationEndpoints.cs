using System.Text;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

namespace ExitPass.PaymentOrchestrator.Api.Endpoints;

/// <summary>
/// Maps the AUB merchant-presented QR XML notification ingress.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.10, 9.13, 12, and 14.
/// SDD v1.2 Reference: Sections 10.5.2, 10.5.3, and 10.7.
/// Authority Boundary: AUB receives its exact acknowledgement only after verified evidence reaches the durable handler boundary.
/// </remarks>
public static class AubQrphNotificationEndpoints
{
    /// <summary>
    /// Maps the AUB QRPh provider notification route. The composition root must opt in explicitly.
    /// </summary>
    public static IEndpointRouteBuilder MapAubQrphNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost("/v1/provider/aub/qrph/notifications", async (
            HttpRequest request,
            AubQrphNotificationProcessor processor,
            CancellationToken cancellationToken) =>
        {
            if (request.ContentLength > AubQrphXmlCodec.MaximumDocumentCharacters)
            {
                return Results.Json(
                    new { error_code = "AUB_QRPH_NOTIFICATION_TOO_LARGE", retryable = false },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            var rawBody = await ReadBoundedAsync(request.Body, cancellationToken);
            if (rawBody is null)
            {
                return Results.Json(
                    new { error_code = "AUB_QRPH_NOTIFICATION_TOO_LARGE", retryable = false },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            var headers = request.Headers.ToDictionary(
                header => header.Key,
                header => header.Value.ToString(),
                StringComparer.OrdinalIgnoreCase);
            var result = await processor.ProcessAsync(
                new ProviderWebhookRequest(headers, rawBody),
                cancellationToken);

            if (result.Acknowledged)
            {
                return Results.Text(
                    AubQrphNotificationProcessor.SuccessAcknowledgement,
                    "text/plain",
                    Encoding.UTF8,
                    StatusCodes.Status200OK);
            }

            return Results.Json(
                new { error_code = result.Code, retryable = result.Retryable },
                statusCode: result.StatusCode);
        });

        return app;
    }

    private static async Task<string?> ReadBoundedAsync(Stream input, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            input,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        var buffer = new char[4096];
        var builder = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            if (builder.Length + read > AubQrphXmlCodec.MaximumDocumentCharacters)
            {
                return null;
            }

            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }
}
