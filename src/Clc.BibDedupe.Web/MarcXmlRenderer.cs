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
                var start = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "https://".Length
                    : value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "http://".Length : 0;
                if (start == 0 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') ||
                    !Uri.TryCreate(value, UriKind.Absolute, out var uri))
                {
                    return false;
                }

                // Uri normalizes empty ports, abbreviated IPv4 and IPv6 prefixes. Inspect the original authority.
                var authority = value.AsSpan(start);
                var end = authority.IndexOfAny('/', '?', '#');
                if (end >= 0)
                {
                    if (!IsValidSuffix(value, start + end))
                        return false;
                    authority = authority[..end];
                }
                if (authority.IsEmpty || authority.ContainsAny('@', '%'))
                    return false;

                var port = authority.LastIndexOf(':');
                if (port > authority.LastIndexOf(']'))
                {
                    if (!ushort.TryParse(authority[(port + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                        return false;
                    authority = authority[..port];
                }

                return uri.HostNameType switch
                {
                    UriHostNameType.IPv4 => authority.SequenceEqual(uri.Host),
                    UriHostNameType.IPv6 => IsIPv6Host(authority),
                    UriHostNameType.Dns => IsDnsHost(authority.ToString()),
                    _ => false
                };
            }

            private static bool IsIPv6Host(ReadOnlySpan<char> authority)
            {
                if (!authority.StartsWith("[") || authority.IndexOf(']') != authority.Length - 1)
                    return false;

                // Uri accepts some zero-prefixed IPv4 octets that browsers interpret differently.
                if (!authority.Contains('.'))
                    return true;

                var octets = authority[(authority.LastIndexOf(':') + 1)..^1].ToString().Split('.');
                return octets.Length == 4 && octets.All(octet =>
                    (octet.Length == 1 || !octet.StartsWith('0')) &&
                    byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out _));
            }

            // .NET 8's IsWellFormedOriginalString can reject %20 alongside escaped UTF-8.
            // Check escapes and literal URI characters without decoding or rewriting the MARC value.
            private static bool IsValidSuffix(string value, int start)
            {
                var fragment = false;
                for (var i = start; i < value.Length; i++)
                {
                    var c = value[i];
                    if (c == '%')
                    {
                        if (!Uri.IsHexEncoding(value, i))
                            return false;
                        i += 2;
                    }
                    else if (c == '#' && !fragment)
                        fragment = true;
                    else if (char.IsAscii(c) && !char.IsAsciiLetterOrDigit(c) && !"-._~!$&'()*+,;=:@/?".Contains(c))
                        return false;
                }
                return true;
            }

            private static bool IsDnsHost(string host)
            {
                try
                {
                    var ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host).TrimEnd('.');
                    // WHATWG "ends in a number" includes 0x followed by zero or more hex digits.
                    var last = ascii[(ascii.LastIndexOf('.') + 1)..];
                    return !last.All(char.IsAsciiDigit) &&
                        !(last.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && last[2..].All(char.IsAsciiHexDigit));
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
