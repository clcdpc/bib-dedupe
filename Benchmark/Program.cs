using System;
using System.Diagnostics;
using Clc.BibDedupe.Web;

namespace Benchmark
{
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

            // Warmup
            MarcXmlRenderer.Transform(marcXml, xsltString);

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++)
            {
                MarcXmlRenderer.Transform(marcXml, xsltString);
            }
            sw.Stop();
            Console.WriteLine($"[BASELINE] Transform took {sw.ElapsedMilliseconds}ms for 1000 iterations.");
        }
    }
}
