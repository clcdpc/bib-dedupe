using System;
using System.Diagnostics;

class Program
{
    static void Main()
    {
        var xsltString = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<xsl:stylesheet version=""1.0"" xmlns:xsl=""http://www.w3.org/1999/XSL/Transform"">
  <xsl:template match=""/"">
    <Result><xsl:value-of select=""Source/Message"" /></Result>
  </xsl:template>
</xsl:stylesheet>";

        var marcXml = "<Source><Message>Hello World</Message></Source>";

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            Clc.BibDedupe.Web.MarcXmlRenderer.Transform(marcXml, xsltString);
        }
        sw.Stop();
        Console.WriteLine($"Transform took {sw.ElapsedMilliseconds}ms");
    }
}
