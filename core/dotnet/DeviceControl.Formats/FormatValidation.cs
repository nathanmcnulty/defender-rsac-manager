using System.Xml;
using System.Xml.Linq;

namespace DeviceControl.Formats;

public sealed record PolicyDiagnostic(string Location, string Message);

public sealed class PolicyValidationException(IReadOnlyList<PolicyDiagnostic> diagnostics)
    : InvalidOperationException(string.Join(Environment.NewLine,
        diagnostics.Select(diagnostic => $"{diagnostic.Location}: {diagnostic.Message}")))
{
    public IReadOnlyList<PolicyDiagnostic> Diagnostics { get; } = diagnostics.ToArray();

    internal static void ThrowIfInvalid(IReadOnlyList<PolicyDiagnostic> diagnostics)
    {
        if (diagnostics.Count != 0)
            throw new PolicyValidationException(diagnostics);
    }
}

internal static class PolicyXml
{
    internal const string PlistPublicId = "-//Apple//DTD PLIST 1.0//EN";
    internal const string PlistSystemId = "http://www.apple.com/DTDs/PropertyList-1.0.dtd";

    internal static XDocument Parse(string xml, bool plist = false)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = plist ? DtdProcessing.Parse : DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 16 * 1024 * 1024,
            MaxCharactersFromEntities = 1024
        });
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (document.DocumentType is { } type)
        {
            if (type.Name != "plist" || type.PublicId != PlistPublicId ||
                type.SystemId != PlistSystemId || !string.IsNullOrEmpty(type.InternalSubset))
            {
                throw new FormatException("Only the standard Apple plist doctype without an internal subset is supported.");
            }

            type.InternalSubset = null;
        }

        return document;
    }

    internal static string Write(XDocument document)
    {
        var output = new System.Text.StringBuilder();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            NewLineHandling = NewLineHandling.Entitize
        }))
        {
            document.Save(writer);
        }

        return output.ToString();
    }
}
