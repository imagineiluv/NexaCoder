using System.IO;
using Xunit;

namespace Shop.Tests
{
    public class HiddenStockImportTests
    {
        [Fact]
        public void Adds_the_good_lines()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 1);
            var errors = StockImport.Read(new StringReader("# delivery 12\r\nPen;3\r\n\r\n  Note ; 20  \r\npen;2\r\n"), inventory);
            Assert.Empty(errors);
            Assert.Equal(6, inventory.StockOf("Pen"));
            Assert.Equal(20, inventory.StockOf("Note"));
            Assert.Equal(2, inventory.Count);
        }

        [Fact]
        public void Reports_the_bad_lines_and_goes_on()
        {
            var inventory = new Inventory();
            var errors = StockImport.Read(new StringReader("Pen;3\n#x\n  Pen;abc \n\nNote\nNote;0\nNote;-2\n;5\nA;1;2\nNote;1.5\nNote;99999999999\nNote;4"), inventory);
            Assert.Equal(new[] { "3: Pen;abc", "5: Note", "6: Note;0", "7: Note;-2", "8: ;5", "9: A;1;2", "10: Note;1.5", "11: Note;99999999999" }, errors);
            Assert.Equal(3, inventory.StockOf("Pen"));
            Assert.Equal(4, inventory.StockOf("Note"));
            Assert.Equal(2, inventory.Count);
        }
    }
}
