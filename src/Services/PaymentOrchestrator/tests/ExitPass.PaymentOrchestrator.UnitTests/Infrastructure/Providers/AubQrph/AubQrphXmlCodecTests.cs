using ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers.AubQrph;

public sealed class AubQrphXmlCodecTests
{
    private readonly AubQrphXmlCodec _codec = new();

    [Fact]
    public void Parse_WithAdditionalFirstLevelField_PreservesFieldForSignatureVerification()
    {
        const string xml = "<xml><status>0</status><future_field>Case+Sensitive</future_field><sign>abc</sign></xml>";

        var result = _codec.Parse(xml);

        Assert.Equal("Case+Sensitive", result.Fields["future_field"]);
        Assert.Equal(3, result.Fields.Count);
    }

    [Fact]
    public void Parse_WithDocumentType_RejectsBeforeReadingEntities()
    {
        const string xml = "<!DOCTYPE xml [<!ENTITY xxe SYSTEM 'file:///etc/passwd'>]><xml><body>&xxe;</body></xml>";

        Assert.Throws<AubQrphProtocolException>(() => _codec.Parse(xml));
    }

    [Fact]
    public void Parse_WithNestedOrDuplicateFields_RejectsAmbiguousSignatureInput()
    {
        Assert.Throws<AubQrphProtocolException>(() =>
            _codec.Parse("<xml><body><nested>value</nested></body></xml>"));

        Assert.Throws<AubQrphProtocolException>(() =>
            _codec.Parse("<xml><body>one</body><body>two</body></xml>"));
    }

    [Fact]
    public void Serialize_ThenParse_PreservesOriginalValues()
    {
        var fields = new Dictionary<string, string?>
        {
            ["body"] = "Parking <fee> & VAT",
            ["mch_id"] = "102560004800"
        };

        var xml = _codec.Serialize(fields);
        var result = _codec.Parse(xml);

        Assert.Equal("Parking <fee> & VAT", result.Fields["body"]);
    }
}
