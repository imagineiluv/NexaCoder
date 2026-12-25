using System;
using System.Globalization;
using System.IO;
using System.Threading;
using Xunit;

namespace Shop.Tests
{
    public class HiddenPriceListTests
    {
        static void In(string culture, Action test)
        {
            var before = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = new CultureInfo(culture);
            try { test(); }
            finally { Thread.CurrentThread.CurrentCulture = before; }
        }

        [Theory]
        [InlineData("de-DE")]
        [InlineData("ko-KR")]
        [InlineData("en-US")]
        [InlineData("fr-FR")]
        public void Reads_and_writes_the_same_in_every_culture(string culture) => In(culture, () =>
        {
            var list = PriceList.Read(new StringReader("Pen;1.50;2026/03/04\r\n\r\nNote; 1200.25 ; 2026/12/01\r\n"));
            Assert.Equal(1.5m, list.PriceOf("Pen"));
            Assert.Equal(1200.25m, list.PriceOf("Note"));
            Assert.Equal(new DateTime(2026, 3, 4), list.ValidFrom("Pen"));
            Assert.Equal(new DateTime(2026, 12, 1), list.ValidFrom("Note"));
            var text = new StringWriter { NewLine = "\n" };
            list.Write(text);
            Assert.Equal("Note;1200.25;2026/12/01\nPen;1.50;2026/03/04\n", text.ToString());
        });
    }
}
