using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ExitPass.PaymentOrchestrator.Infrastructure.Providers.AubQrph;

/// <summary>
/// Encodes and securely decodes the flat XML messages used by AUB QRPh.
/// </summary>
/// <remarks>
/// BRD v1.2 Reference: Sections 9.10 and 12.
/// SDD v1.2 Reference: Sections 10.5.1 and 10.5.2.
/// Authority Boundary: The codec preserves every first-level response field so the complete signed field set is verified.
/// </remarks>
public sealed class AubQrphXmlCodec
{
    /// <summary>
    /// Maximum supported XML character count for an AUB message.
    /// </summary>
    public const int MaximumDocumentCharacters = 262_144;

    private const int MaximumFields = 128;
    private const int MaximumFieldCharacters = 65_536;

    /// <summary>
    /// Serializes a flat AUB field collection under the required <c>xml</c> root element.
    /// </summary>
    public string Serialize(IEnumerable<KeyValuePair<string, string?>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var materialized = fields
            .Where(pair => pair.Value is not null)
            .ToArray();

        if (materialized.Length > MaximumFields)
        {
            throw new AubQrphProtocolException("AUB_QRPH_TOO_MANY_FIELDS", "AUB QRPh message contains too many fields.");
        }

        using var writer = new StringWriterWithEncoding(Encoding.UTF8);
        using (var xmlWriter = XmlWriter.Create(writer, new XmlWriterSettings
        {
            Encoding = Encoding.UTF8,
            OmitXmlDeclaration = true,
            Indent = false,
            CloseOutput = false
        }))
        {
            xmlWriter.WriteStartElement("xml");
            foreach (var pair in materialized)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    throw new AubQrphProtocolException("AUB_QRPH_INVALID_FIELD_NAME", "AUB QRPh field name is required.");
                }

                if (pair.Value!.Length > MaximumFieldCharacters)
                {
                    throw new AubQrphProtocolException("AUB_QRPH_FIELD_TOO_LARGE", "AUB QRPh field value is too large.");
                }

                try
                {
                    XmlConvert.VerifyName(pair.Key);
                }
                catch (XmlException ex)
                {
                    throw new AubQrphProtocolException("AUB_QRPH_INVALID_FIELD_NAME", ex.Message);
                }

                xmlWriter.WriteElementString(pair.Key, pair.Value);
            }

            xmlWriter.WriteEndElement();
        }

        var result = writer.ToString();
        if (result.Length > MaximumDocumentCharacters)
        {
            throw new AubQrphProtocolException("AUB_QRPH_MESSAGE_TOO_LARGE", "AUB QRPh message is too large.");
        }

        return result;
    }

    /// <summary>
    /// Parses a flat AUB XML document without DTD, entity, external-resource, duplicate-field, or nested-element support.
    /// </summary>
    public AubQrphXmlMessage Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new AubQrphProtocolException("AUB_QRPH_EMPTY_XML", "AUB QRPh XML message is required.");
        }

        if (xml.Length > MaximumDocumentCharacters)
        {
            throw new AubQrphProtocolException("AUB_QRPH_MESSAGE_TOO_LARGE", "AUB QRPh message is too large.");
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumDocumentCharacters,
                MaxCharactersFromEntities = 0,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            });

            var document = XDocument.Load(reader, LoadOptions.None);
            var root = document.Root;
            if (root is null ||
                root.Name.Namespace != XNamespace.None ||
                !string.Equals(root.Name.LocalName, "xml", StringComparison.Ordinal) ||
                root.HasAttributes)
            {
                throw new AubQrphProtocolException("AUB_QRPH_INVALID_ROOT", "AUB QRPh XML root element must be 'xml'.");
            }

            if (root.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            {
                throw new AubQrphProtocolException("AUB_QRPH_UNEXPECTED_TEXT", "AUB QRPh XML may contain only first-level fields.");
            }

            foreach (var element in root.Elements())
            {
                if (element.Name.Namespace != XNamespace.None || element.HasElements || element.HasAttributes)
                {
                    throw new AubQrphProtocolException("AUB_QRPH_NESTED_XML", "Nested or namespaced AUB QRPh XML fields are not supported.");
                }

                var fieldName = element.Name.LocalName;
                if (fields.ContainsKey(fieldName))
                {
                    throw new AubQrphProtocolException("AUB_QRPH_DUPLICATE_FIELD", "AUB QRPh XML contains a duplicate field.");
                }

                var value = element.Value;
                if (value.Length > MaximumFieldCharacters)
                {
                    throw new AubQrphProtocolException("AUB_QRPH_FIELD_TOO_LARGE", "AUB QRPh field value is too large.");
                }

                fields.Add(fieldName, value);
                if (fields.Count > MaximumFields)
                {
                    throw new AubQrphProtocolException("AUB_QRPH_TOO_MANY_FIELDS", "AUB QRPh message contains too many fields.");
                }
            }
        }
        catch (AubQrphProtocolException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            throw new AubQrphProtocolException("AUB_QRPH_INVALID_XML", ex.Message);
        }

        return new AubQrphXmlMessage(fields);
    }

    private sealed class StringWriterWithEncoding : StringWriter
    {
        public StringWriterWithEncoding(Encoding encoding) => Encoding = encoding;

        public override Encoding Encoding { get; }
    }
}

/// <summary>
/// Represents the complete first-level AUB XML field map.
/// </summary>
public sealed record AubQrphXmlMessage(IReadOnlyDictionary<string, string> Fields);
