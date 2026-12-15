using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Xml.Xsl;
using System.Xml;

namespace Clc.BibDedupe.Web
{
    public static class MarcXmlRenderer
    {
        private static readonly ConcurrentDictionary<string, XslCompiledTransform> _xsltCache = new();

        // Transform with XSLT from a string
        public static string Transform(string marcXml, string xsltString, int? bibId = null, string? bibUrl = null)
        {
            if (!_xsltCache.TryGetValue(xsltString, out var xslt))
            {
                xslt = new XslCompiledTransform();
                var xsltSettings = new XsltSettings(enableDocumentFunction: false, enableScript: false);
                using var xsltReader = XmlReader.Create(new StringReader(xsltString),
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                var resolver = new StylesheetResolver();
                xslt.Load(xsltReader, xsltSettings, resolver);
                if (!resolver.HasExternalStylesheets)
                {
                    xslt = _xsltCache.GetOrAdd(xsltString, xslt);
                }
            }

            using var xmlReader = XmlReader.Create(new StringReader(marcXml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });

            var sb = new StringBuilder();
            using var writer = XmlWriter.Create(new StringWriter(sb),
                new XmlWriterSettings { OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Fragment });

            var arguments = new XsltArgumentList();
            arguments.AddExtensionObject("urn:clc:marc-links", new MarcLinks());
            if (bibId is > 0 && !string.IsNullOrWhiteSpace(bibUrl))
            {
                arguments.AddParam("bibId", "", bibId.Value.ToString(CultureInfo.InvariantCulture));
                arguments.AddParam("bibUrl", "", bibUrl);
            }
            xslt.Transform(xmlReader, arguments, writer);
            return sb.ToString();
        }

        // Transform with XSLT from a file
        public static string TransformFile(string marcXml, string xsltPath, int? bibId = null, string? bibUrl = null)
            => Transform(marcXml, File.ReadAllText(xsltPath), bibId, bibUrl);

        private sealed class MarcLinks
        {
            public bool IsResourceUrl(string value)
            {
                if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') ||
                    !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                    !uri.IsWellFormedOriginalString())
                {
                    return false;
                }

                // Uri normalizes empty ports and abbreviated IPv4 addresses. Check the original authority.
                var authority = value.AsSpan(uri.Scheme.Length + 3);
                var end = authority.IndexOfAny('/', '?', '#');
                if (end >= 0)
                    authority = authority[..end];
                if (authority.IsEmpty || authority[^1] == ':' || authority.Contains('@'))
                    return false;

                return uri.HostNameType switch
                {
                    UriHostNameType.IPv4 => authority.StartsWith(uri.Host, StringComparison.Ordinal),
                    UriHostNameType.IPv6 => !authority.Contains('%'),
                    UriHostNameType.Dns => IsDnsHost(uri.Host),
                    _ => false
                };
            }

            private static bool IsDnsHost(string host)
            {
                try
                {
                    var ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host).TrimEnd('.');
                    // Browsers interpret a numeric final label as an IPv4 address.
                    var last = ascii[(ascii.LastIndexOf('.') + 1)..];
                    return !last.All(char.IsAsciiDigit);
                }
                catch (ArgumentException)
                {
                    return false;
                }
            }
        }

        private sealed class StylesheetResolver : XmlUrlResolver
        {
            public bool HasExternalStylesheets { get; private set; }

            public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
            {
                HasExternalStylesheets = true;
                return base.GetEntity(absoluteUri, role, ofObjectToReturn);
            }
        }
    }
}
