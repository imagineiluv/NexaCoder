using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Whether the XML files that the build and WPF read are still XML: XAML, resources, project and configuration files. A tag
    /// that lost its end makes the whole file unreadable, and the next edits then start from a file that nothing can check.
    /// </summary>
    public static class XmlChecker
    {
        static readonly string[] Extensions = { ".xaml", ".resx", ".csproj", ".props", ".targets", ".config", ".settings" };

        public static bool IsXml(string path) => Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

        /// <summary>The first error of the text, at most one: what follows it cannot be read.</summary>
        public static IReadOnlyList<SyntaxProblem> Errors(string text)
        {
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                while (reader.Read())
                {
                }

                return Array.Empty<SyntaxProblem>();
            }
            catch (XmlException ex)
            {
                return new[] { new SyntaxProblem(Math.Max(1, ex.LineNumber), Math.Max(1, ex.LinePosition), "XML", ex.Message) };
            }
        }
    }
}
