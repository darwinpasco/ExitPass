using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphCanonicalizerTests
{
    [Fact]
    public void Canonicalize_WithUnorderedAndEmptyFields_UsesAsciiOrderAndPreservesOriginalValues()
    {
        var fields = new Dictionary<string, string?>
        {
            ["total_fee"] = "5000",
            ["body"] = "Parking fee + VAT / test",
            ["sign"] = "MUST-BE-EXCLUDED",
            ["mch_id"] = "102560004800",
            ["empty"] = string.Empty,
            ["missing"] = null
        };

        var canonical = AubQrphCanonicalizer.Canonicalize(fields);

        Assert.Equal(
            "body=Parking fee + VAT / test&mch_id=102560004800&total_fee=5000",
            canonical);
    }

    [Fact]
    public void Canonicalize_WithAdditionalResponseFields_IncludesEveryNonEmptyFieldExceptSign()
    {
        var fields = new Dictionary<string, string?>
        {
            ["status"] = "0",
            ["result_code"] = "0",
            ["future_provider_field"] = "KeepCase+Value/One",
            ["sign"] = "ignored"
        };

        Assert.Equal(
            "future_provider_field=KeepCase+Value/One&result_code=0&status=0",
            AubQrphCanonicalizer.Canonicalize(fields));
    }

    [Theory]
    [InlineData("SIGN")]
    [InlineData("Sign")]
    public void Canonicalize_WithCaseAliasForSignatureField_RejectsAmbiguousUnsignedField(string alias)
    {
        var fields = new[]
        {
            new KeyValuePair<string, string?>("mch_id", "102560004800"),
            new KeyValuePair<string, string?>(alias, "must-not-be-dropped")
        };

        var exception = Assert.Throws<AubQrphProtocolException>(() =>
            AubQrphCanonicalizer.Canonicalize(fields));

        Assert.Equal("AUB_QRPH_AMBIGUOUS_SIGN_FIELD", exception.Code);
    }

    [Fact]
    public void Canonicalize_WithCaseVariantSemanticDuplicate_RejectsAmbiguousFields()
    {
        var fields = new[]
        {
            new KeyValuePair<string, string?>("mch_id", "102560004800"),
            new KeyValuePair<string, string?>("MCH_ID", "different")
        };

        var exception = Assert.Throws<AubQrphProtocolException>(() =>
            AubQrphCanonicalizer.Canonicalize(fields));

        Assert.Equal("AUB_QRPH_DUPLICATE_SEMANTIC_FIELD", exception.Code);
    }
}
