using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Shop.Tests
{
    public class HiddenRetryTests
    {
        static readonly TimeSpan Short = TimeSpan.FromMilliseconds(5);

        [Fact]
        public async Task Gives_the_first_result()
        {
            int calls = 0;
            var result = await Retry.RunAsync(async _ => { await Task.Yield(); if (++calls < 3) throw new InvalidOperationException(); return calls * 10; }, 5, Short, CancellationToken.None);
            Assert.Equal((30, 3), (result, calls));
        }

        [Fact]
        public async Task Throws_the_last_exception_as_it_is()
        {
            int calls = 0;
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Retry.RunAsync<int>(_ => throw new InvalidOperationException("call " + ++calls), 3, TimeSpan.FromMilliseconds(300), CancellationToken.None));
            Assert.Equal("call 3", error.Message);
            Assert.InRange(watch.ElapsedMilliseconds, 500, 870);
        }

        [Fact]
        public async Task Cancelling_ends_the_waiting()
        {
            int calls = 0;
            using var cancel = new CancellationTokenSource(100);
            var watch = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Retry.RunAsync<int>(_ => { calls++; throw new InvalidOperationException(); }, 5, TimeSpan.FromSeconds(20), cancel.Token));
            Assert.True(watch.ElapsedMilliseconds < 5000);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task Cancelling_inside_of_the_action_is_not_tried_again()
        {
            int calls = 0;
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Retry.RunAsync<int>(token =>
            {
                calls++;
                cancel.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(1);
            }, 5, TimeSpan.Zero, cancel.Token));
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task At_least_one_attempt_is_needed() =>
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Retry.RunAsync(_ => Task.FromResult(1), 0, Short, CancellationToken.None));
    }
}
