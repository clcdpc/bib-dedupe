using System;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Xsl;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FluentAssertions;
using Clc.BibDedupe.Web;

namespace Clc.BibDedupe.Web.Tests
{
    [TestClass]
    public class MarcXmlRendererTests
    {
        private const string XsltString = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<xsl:stylesheet version=""1.0"" xmlns:xsl=""http://www.w3.org/1999/XSL/Transform"">
  <xsl:template match=""/"">
    <Result><xsl:value-of select=""Source/Message"" /></Result>
  </xsl:template>
</xsl:stylesheet>";

        private const string MarcXml = "<Source><Message>Hello World</Message></Source>";
        private const string ExpectedOutput = "<Result>Hello World</Result>";

        [TestMethod]
        public void Transform_ShouldReturnTransformedXml_GivenValidXmlAndXslt()
        {
            var result = MarcXmlRenderer.Transform(MarcXml, XsltString);

            result.Should().Be(ExpectedOutput);
        }

        [TestMethod]
        public void TransformFile_ShouldReturnTransformedXml_GivenValidXmlAndXsltPath()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(tempFile, XsltString);

                var result = MarcXmlRenderer.TransformFile(MarcXml, tempFile);

                result.Should().Be(ExpectedOutput);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [TestMethod]
        public void TransformFile_ShouldRender_AfterMalformedStylesheetIsRepaired()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(tempFile, "<");
                Action render = () => MarcXmlRenderer.TransformFile(MarcXml, tempFile);
                render.Should().Throw<XsltException>();

                File.WriteAllText(tempFile, XsltString);
                MarcXmlRenderer.TransformFile(MarcXml, tempFile).Should().Be(ExpectedOutput);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [TestMethod]
        public void TransformFile_ShouldUseUpdatedContents_WhenStylesheetIsReplaced()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(tempFile, XsltString);
                MarcXmlRenderer.TransformFile(MarcXml, tempFile).Should().Be(ExpectedOutput);

                File.WriteAllText(tempFile, XsltString.Replace("Result", "Updated", StringComparison.Ordinal));
                MarcXmlRenderer.TransformFile(MarcXml, tempFile).Should().Be("<Updated>Hello World</Updated>");
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [TestMethod]
        [DataRow("include")]
        [DataRow("import")]
        public void TransformFile_ShouldUseUpdatedTemplate_WhenExternalStylesheetIsReplaced(string directive)
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var mainPath = Path.Combine(directory.FullName, "main.xslt");
                var externalPath = Path.Combine(directory.FullName, "external.xslt");
                XNamespace xslt = "http://www.w3.org/1999/XSL/Transform";
                new XElement(xslt + "stylesheet",
                    new XAttribute("version", "1.0"),
                    new XElement(xslt + directive, new XAttribute("href", new Uri(externalPath).AbsoluteUri)))
                    .Save(mainPath);

                File.WriteAllText(externalPath, XsltString);
                MarcXmlRenderer.TransformFile(MarcXml, mainPath).Should().Be(ExpectedOutput);

                File.WriteAllText(externalPath, XsltString.Replace("Result", "Updated", StringComparison.Ordinal));
                MarcXmlRenderer.TransformFile(MarcXml, mainPath).Should().Be("<Updated>Hello World</Updated>");
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [TestMethod]
        public void TransformFile_ShouldRender_AfterMissingStylesheetIsCreated()
        {
            var tempFile = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                Action render = () => MarcXmlRenderer.TransformFile(MarcXml, tempFile);
                render.Should().Throw<FileNotFoundException>();

                File.WriteAllText(tempFile, XsltString);
                MarcXmlRenderer.TransformFile(MarcXml, tempFile).Should().Be(ExpectedOutput);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [TestMethod]
        public void Transform_ShouldRenderEachInput_WhenStylesheetIsUnchanged()
        {
            const string secondInput = "<Source><Message>Second record</Message></Source>";

            MarcXmlRenderer.Transform(MarcXml, XsltString).Should().Be(ExpectedOutput);
            MarcXmlRenderer.Transform(secondInput, XsltString).Should().Be("<Result>Second record</Result>");
            MarcXmlRenderer.Transform(MarcXml, XsltString).Should().Be(ExpectedOutput);
        }

        [TestMethod]
        public void TransformFile_ShouldRenderIndependentRecords_WhenCalledConcurrently()
        {
            var directory = AppContext.BaseDirectory;
            var stylesheet = Path.Combine(directory, "marc-to-html.xslt");
            var records = new[]
            {
                File.ReadAllText(Path.Combine(directory, "TestData", "left.xml")),
                File.ReadAllText(Path.Combine(directory, "TestData", "right.xml"))
            };
            var expected = records.Select(record => MarcXmlRenderer.TransformFile(record, stylesheet)).ToArray();
            expected[0].Should().NotBe(expected[1]);

            Parallel.For(0, 32, index =>
            {
                var recordIndex = index % records.Length;
                MarcXmlRenderer.TransformFile(records[recordIndex], stylesheet).Should().Be(expected[recordIndex]);
            });
        }

        [TestMethod]
        public void Transform_ShouldThrowXmlException_GivenInvalidXml()
        {
            var invalidXml = "<Source><Message>Hello World</Message></Invalid>";

            Action act = () => MarcXmlRenderer.Transform(invalidXml, XsltString);

            act.Should().Throw<XmlException>();
        }

        [TestMethod]
        public void Transform_ShouldThrowXsltException_GivenInvalidXslt()
        {
            var invalidXslt = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<xsl:stylesheet version=""1.0"" xmlns:xsl=""http://www.w3.org/1999/XSL/Transform"">
  <xsl:template match=""/"">
    <Result><xsl:value-of select=""Source/Message"" </Result>
  </xsl:template>
</xsl:stylesheet>";

            Action act = () => MarcXmlRenderer.Transform(MarcXml, invalidXslt);

            act.Should().Throw<Exception>(); // Catch base Exception as it could be XmlException or XsltException during load
        }
    }
}
