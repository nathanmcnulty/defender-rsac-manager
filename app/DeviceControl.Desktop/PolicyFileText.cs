using System.Text;
using System.Xml;

namespace DeviceControl.Desktop;

internal static class PolicyFileText
{
    // UTF-32 LE starts with the UTF-16 LE BOM, so check it first.
    private static readonly Encoding[] UnicodeEncodings =
        [Encoding.UTF32, new UTF32Encoding(bigEndian: true, byteOrderMark: true),
         Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode];

    internal static async Task<string> Read(Stream input, bool xml)
    {
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer);
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        var encoding = Encoding.UTF8;
        var bomLength = 0;
        foreach (var unicode in UnicodeEncodings)
        {
            if (!bytes.StartsWith(unicode.Preamble))
                continue;
            encoding = unicode;
            bomLength = unicode.Preamble.Length;
            break;
        }

        if (xml)
        {
            // Read only the first node for encoding detection. The format parser still
            // validates the XML and its doctype after decoding.
            buffer.Position = 0;
            using var reader = new XmlTextReader(buffer)
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null
            };
            if (reader.Read())
                encoding = reader.Encoding ?? encoding;
        }

        try
        {
            var strict = Encoding.GetEncoding(encoding.CodePage,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return strict.GetString(bytes[bomLength..]);
        }
        catch (DecoderFallbackException error)
        {
            throw new FormatException("Policy file contains invalid text encoding.", error);
        }
    }
}
