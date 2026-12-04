using System.Reflection;
using System.Text.Json;
using ExitPass.PaymentOrchestrator.Application.Abstractions.Providers;
using ExitPass.PaymentOrchestrator.Infrastructure.Persistence;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Persistence;

public sealed class ProviderSessionDiagnosticEvidenceTests
{
    [Theory]
    [InlineData("Bearer provider-secret")]
    [InlineData("Bearer\tprovider-secret")]
    [InlineData("Basic\r\nprovider-secret")]
    [InlineData("Authorization\t:\r\nBearer\tprovider-secret")]
    [InlineData("Authorization \r\n Basic \t provider-secret")]
    [InlineData("private_key=provider-secret")]
    [InlineData("client-secret: provider-secret")]
    [InlineData("password=provider-secret")]
    [InlineData("credential=provider-secret")]
    [InlineData("signature=provider-secret")]
    [InlineData("access_token=provider-secret")]
    [InlineData("qr_data=provider-secret")]
    [InlineData("-----BEGIN PRIVATE KEY----- provider-secret")]
    public void OptionalSafeText_RedactsCredentialKeySignatureAndQrMaterial(string unsafeText)
    {
        var result = ProviderDiagnosticTextSafety.OptionalSafeText(unsafeText, 256);

        Assert.NotNull(result);
        Assert.Contains("REDACTED", result, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-secret", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Parent merchant do not have order authorisation")]
    [InlineData("Order authorization is unavailable")]
    [InlineData("Communication accepted")]
    public void OptionalSafeText_PreservesOrdinaryBoundedAubMessages(string providerText)
    {
        Assert.Equal(providerText, ProviderDiagnosticTextSafety.OptionalSafeText(providerText, 256));
    }

    [Fact]
    public void BuildInitiationFailureEvidenceJson_RetainsOnlyBoundedAubDiagnosticsAndCorrelation()
    {
        var providerSessionRecordId = Guid.Parse("5c4c68a0-d833-451f-8523-4fefe3b27551");
        var paymentAttemptId = Guid.Parse("f6f028e5-0473-4660-9bef-6cf51501087e");
        var correlationId = Guid.Parse("8f574d0a-7498-4fc4-ba33-abc84ec9bc9a");
        var observedAt = DateTimeOffset.Parse("2026-12-03T11:16:30.020Z");
        var evidence = new ProviderPaymentInitiationDiagnosticEvidence(
            "AUB_QRPH_INITIATION_FAILED",
            ProviderPaymentInitiationFailureClassification.SecurityOrConfiguration,
            200,
            "AUB_QRPH_INVALID_SIGNATURE",
            null,
            "pay.instapay.native.v2",
            "CREATE_RESPONSE_SIGNATURE",
            null,
            null,
            observedAt,
            correlationId,
            ProviderStatus: "1",
            ProviderMessage: "Authorization\t :\r\nBearer\tprovider-secret",
            ProviderResultCode: "ORDER_AUTHORIZATION_MISSING",
            ProviderErrorCode: "PARENT_NOT_AUTHORIZED",
            ProviderErrorMessage: "Contact ops@example.test for merchant 102560004800",
            ProviderSignatureState: "INVALID",
            ProviderTextVerification: "UNVERIFIED");
        var method = typeof(ProviderSessionRepository).GetMethod(
            "BuildInitiationFailureEvidenceJson",
            BindingFlags.NonPublic | BindingFlags.Static);

        var json = Assert.IsType<string>(method?.Invoke(
            null,
            [providerSessionRecordId, paymentAttemptId, evidence]));
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal(providerSessionRecordId, root.GetProperty("provider_session_record_id").GetGuid());
        Assert.Equal(paymentAttemptId, root.GetProperty("payment_attempt_id").GetGuid());
        Assert.Equal(correlationId, root.GetProperty("correlation_id").GetGuid());
        Assert.Equal(200, root.GetProperty("provider_http_status").GetInt32());
        Assert.Equal("AUB_QRPH_INVALID_SIGNATURE", root.GetProperty("provider_diagnostic_code").GetString());
        Assert.Equal("pay.instapay.native.v2", root.GetProperty("provider_operation").GetString());
        Assert.Equal("CREATE_RESPONSE_SIGNATURE", root.GetProperty("provider_failure_stage").GetString());
        Assert.Equal("1", root.GetProperty("provider_status").GetString());
        Assert.Equal("REDACTED", root.GetProperty("provider_message").GetString());
        Assert.Equal("ORDER_AUTHORIZATION_MISSING", root.GetProperty("provider_result_code").GetString());
        Assert.Equal("PARENT_NOT_AUTHORIZED", root.GetProperty("provider_error_code").GetString());
        Assert.Equal("Contact REDACTED for merchant REDACTED", root.GetProperty("provider_error_message").GetString());
        Assert.Equal("INVALID", root.GetProperty("provider_signature_state").GetString());
        Assert.Equal("UNVERIFIED", root.GetProperty("provider_text_verification").GetString());
        Assert.Equal(observedAt, root.GetProperty("observed_at_utc").GetDateTimeOffset());
        Assert.DoesNotContain("provider-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ops@example.test", json, StringComparison.Ordinal);
        Assert.DoesNotContain("102560004800", json, StringComparison.Ordinal);
    }
}
