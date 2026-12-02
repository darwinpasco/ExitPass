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
}
