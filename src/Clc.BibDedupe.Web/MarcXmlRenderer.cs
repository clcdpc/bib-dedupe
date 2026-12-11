using System.Collections.Concurrent;
using System.Text;
using System.Xml.Xsl;
using System.Xml;

namespace Clc.BibDedupe.Web
{
    public static class MarcXmlRenderer
    {
        private static readonly ConcurrentDictionary<string, XslCompiledTransform> _xsltCache = new();

        // Transform with XSLT from a string
        public static string Transform(string marcXml, string xsltString)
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

            xslt.Transform(xmlReader, null, writer);
            return sb.ToString();
        }

        // Transform with XSLT from a file
        public static string TransformFile(string marcXml, string xsltPath)
            => Transform(marcXml, File.ReadAllText(xsltPath));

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
