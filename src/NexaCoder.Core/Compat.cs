using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace System.Runtime.CompilerServices
{
    /// <summary>Lets C# 9 records and init accessors compile for .NET Framework.</summary>
    public static class IsExternalInit
    {
    }
}

namespace NexaCoder
{
    /// <summary>
    /// .NET Framework 4.8 counterparts of newer BCL members. Namespaces under NexaCoder see these without a using.
    /// </summary>
    public static class Compat
    {
        public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static bool IsMacOS => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        public static string OSName => IsWindows ? "Windows" : IsMacOS ? "macOS" : "Linux";

        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

        public static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;

        // ---- string -------------------------------------------------------------------------

        public static bool Contains(this string s, string value, StringComparison comparison) => s.IndexOf(value, comparison) >= 0;

        public static bool Contains(this string s, char value) => s.IndexOf(value) >= 0;

        public static bool StartsWith(this string s, char value) => s.Length > 0 && s[0] == value;

        public static bool EndsWith(this string s, char value) => s.Length > 0 && s[s.Length - 1] == value;

        public static string[] Split(this string s, char separator, StringSplitOptions options = StringSplitOptions.None) =>
            s.Split(new[] { separator }, options);

        public static string[] Split(this string s, char separator, int count, StringSplitOptions options = StringSplitOptions.None) =>
            s.Split(new[] { separator }, count, options);

        public static string[] Split(this string s, string separator, StringSplitOptions options = StringSplitOptions.None) =>
            s.Split(new[] { separator }, options);

        public static string Replace(this string s, string oldValue, string? newValue, StringComparison comparison)
        {
            if (oldValue.Length == 0) throw new ArgumentException("The old value cannot be empty.", nameof(oldValue));
            var sb = new StringBuilder();
            int pos = 0;
            while (true)
            {
                int i = s.IndexOf(oldValue, pos, comparison);
                if (i < 0) break;
                sb.Append(s, pos, i - pos).Append(newValue);
                pos = i + oldValue.Length;
            }

            return pos == 0 ? s : sb.Append(s, pos, s.Length - pos).ToString();
        }

        // ---- arrays and collections ---------------------------------------------------------

        /// <summary>Elements from <paramref name="start"/> up to (not including) <paramref name="end"/>, like array[start..end].</summary>
        public static T[] SubArray<T>(this T[] array, int start, int end)
        {
            if (start < 0 || end > array.Length || start > end) throw new ArgumentOutOfRangeException(nameof(start));
            var result = new T[end - start];
            Array.Copy(array, start, result, 0, result.Length);
            return result;
        }

        public static T[] SubArray<T>(this T[] array, int start) => array.SubArray(start, array.Length);

        public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
        {
            key = pair.Key;
            value = pair.Value;
        }

        public static TValue? GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key, TValue? defaultValue = default) =>
            dictionary.TryGetValue(key, out var value) ? value : defaultValue;

        public static bool TryAdd<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, TValue value)
            where TKey : notnull
        {
            if (dictionary.ContainsKey(key)) return false;
            dictionary.Add(key, value);
            return true;
        }

        public static IEnumerable<T> SkipLast<T>(this IEnumerable<T> source, int count)
        {
            var buffer = new Queue<T>();
            foreach (var item in source)
            {
                buffer.Enqueue(item);
                if (buffer.Count > count) yield return buffer.Dequeue();
            }
        }

        public static IEnumerable<T> TakeLast<T>(this IEnumerable<T> source, int count)
        {
            var buffer = new Queue<T>();
            foreach (var item in source)
            {
                buffer.Enqueue(item);
                if (buffer.Count > count) buffer.Dequeue();
            }

            return buffer;
        }

        // ---- paths --------------------------------------------------------------------------

        /// <summary>Path.GetRelativePath for .NET Framework. Returns <paramref name="path"/> unchanged when no relative form exists.</summary>
        public static string GetRelativePath(string relativeTo, string path)
        {
            var comparison = IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var from = Path.GetFullPath(relativeTo).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var to = Path.GetFullPath(path);
            if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), comparison)) return to;

            var fromParts = from.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            var toParts = to.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            int common = 0;
            while (common < fromParts.Length && common < toParts.Length && string.Equals(fromParts[common], toParts[common], comparison)) common++;

            var parts = new List<string>();
            for (int i = common; i < fromParts.Length; i++) parts.Add("..");
            for (int i = common; i < toParts.Length; i++) parts.Add(toParts[i]);
            return parts.Count == 0 ? "." : string.Join(Path.DirectorySeparatorChar.ToString(), parts);
        }
    }
}
