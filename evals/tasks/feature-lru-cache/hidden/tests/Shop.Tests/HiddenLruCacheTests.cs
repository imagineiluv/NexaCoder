using System;
using System.Linq;
using Xunit;

namespace Shop.Tests
{
    public class HiddenLruCacheTests
    {
        static string Keys(LruCache<string, int> cache, params string[] keys) => string.Join("", keys.Where(k => cache.TryGet(k, out _)));

        [Fact]
        public void Drops_the_least_recently_used()
        {
            var cache = new LruCache<string, int>(3);
            cache.Set("a", 1);
            cache.Set("b", 2);
            cache.Set("c", 3);
            Assert.True(cache.TryGet("a", out int a));
            Assert.Equal(1, a);
            cache.Set("d", 4);
            Assert.Equal(3, cache.Count);
            Assert.Equal("acd", Keys(cache, "a", "b", "c", "d"));
        }

        [Fact]
        public void Changing_a_value_uses_the_item_and_drops_nothing()
        {
            var cache = new LruCache<string, int>(2);
            cache.Set("a", 1);
            cache.Set("b", 2);
            cache.Set("a", 5);
            Assert.Equal(2, cache.Count);
            cache.Set("c", 3);
            Assert.False(cache.TryGet("b", out _));
            Assert.True(cache.TryGet("a", out int a));
            Assert.Equal(5, a);
        }

        [Fact]
        public void A_missing_key_changes_nothing()
        {
            var cache = new LruCache<string, int>(1);
            Assert.False(cache.TryGet("x", out int value));
            Assert.Equal((0, 0), (value, cache.Count));
            cache.Set("a", 1);
            cache.Set("b", 2);
            Assert.Equal("b", Keys(cache, "a", "b"));
        }

        [Fact]
        public void The_capacity_must_be_positive() => Assert.Throws<ArgumentOutOfRangeException>(() => new LruCache<int, int>(0));
    }
}
