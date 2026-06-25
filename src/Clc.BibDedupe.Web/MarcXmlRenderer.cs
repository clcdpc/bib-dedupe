using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Xml.Xsl;
using System.Xml;

namespace Clc.BibDedupe.Web
{
    public static class MarcXmlRenderer
    {
        private static readonly ConcurrentDictionary<string, XslCompiledTransform> _xsltCache = new();
        private static readonly ConcurrentDictionary<string, string> _fileCache = new();

        // Transform with XSLT from a string
        public static string Transform(string marcXml, string xsltString)
        {
            var xslt = _xsltCache.GetOrAdd(xsltString, key =>
            {
                var transform = new XslCompiledTransform();
                var xsltSettings = new XsltSettings(enableDocumentFunction: false, enableScript: false);
                using var xsltReader = XmlReader.Create(new StringReader(key),
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                transform.Load(xsltReader, xsltSettings, new XmlUrlResolver());
                return transform;
            });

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
        {
            var xsltString = _fileCache.GetOrAdd(xsltPath, path => File.ReadAllText(path));
            return Transform(marcXml, xsltString);
        }
    }
}
