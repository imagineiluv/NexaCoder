using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Cli
{
    /// <summary>eval --jobs: several runs at the same time, which a server that batches requests (vLLM) handles well.</summary>
    internal static class EvalJobs
    {
        /// <summary>Runs all of it, at most <paramref name="jobs"/> at a time, started in order; the results keep the order.</summary>
        public static async Task<T[]> RunAsync<T>(IReadOnlyList<Func<Task<T>>> work, int jobs)
        {
            var results = new T[work.Count];
            int next = -1;
            bool failed = false;
            async Task Worker()
            {
                while (!Volatile.Read(ref failed))
                {
                    int i = Interlocked.Increment(ref next);
                    if (i >= work.Count) return;
                    try
                    {
                        results[i] = await work[i]();
                    }
                    catch
                    {
                        Volatile.Write(ref failed, true); // nothing new is started; what runs ends first
                        throw;
                    }
                }
            }

            var workers = new List<Task>();
            for (int i = 0; i < Math.Min(Math.Max(1, jobs), work.Count); i++) workers.Add(Task.Run(Worker));
            await Task.WhenAll(workers);
            return results;
        }
    }

    /// <summary>What one run prints: at once, or, when others run at the same time, together at its end.</summary>
    internal sealed class EvalOutput
    {
        static readonly object ConsoleLock = new();
        readonly List<(string Text, ConsoleColor? Color)>? _held;

        public EvalOutput(bool hold) => _held = hold ? new List<(string, ConsoleColor?)>() : null;

        public void Line(string text = "") => Write(text + Environment.NewLine);

        public void Write(string text, ConsoleColor? color = null)
        {
            if (_held is null) Print(text, color);
            else
            {
                // A tool's progress may come from another thread.
                lock (_held) _held.Add((text, color));
            }
        }

        public void Flush()
        {
            if (_held is null) return;
            lock (ConsoleLock)
            {
                lock (_held)
                {
                    foreach (var (text, color) in _held) Print(text, color);
                    _held.Clear();
                }
            }
        }

        static void Print(string text, ConsoleColor? color)
        {
            if (color is ConsoleColor c) Console.ForegroundColor = c;
            Console.Write(text);
            if (color is not null) Console.ResetColor();
        }
    }
}
