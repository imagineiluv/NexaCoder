using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Shop.Tests
{
    public class HiddenThreadTests
    {
        static void Together(Action<int> action)
        {
            using var start = new Barrier(8);
            Task.WaitAll(Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(() => { start.SignalAndWait(); action(i); }, TaskCreationOptions.LongRunning)).ToArray());
        }

        [Fact]
        public void Every_added_item_counts()
        {
            var inventory = new Inventory();
            Together(_ => { for (int i = 0; i < 40000; i++) inventory.Add("P" + i % 50, 1); });
            Assert.Equal(50, inventory.Count);
            Assert.All(Enumerable.Range(0, 50), i => Assert.Equal(6400, inventory.StockOf("P" + i)));
        }

        [Fact]
        public void No_item_is_taken_twice()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 100000);
            int taken = 0;
            Together(_ =>
            {
                for (int i = 0; i < 20000; i++)
                {
                    try { inventory.Remove("Pen", 1); Interlocked.Increment(ref taken); }
                    catch (InvalidOperationException) { return; }
                }
            });
            Assert.Equal(100000, taken);
            Assert.Equal(0, inventory.StockOf("Pen"));
        }
    }
}
