using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shop
{
    public static class Retry
    {
        /// <summary>Calls <paramref name="action"/> until it succeeds, at most <paramref name="attempts"/> times.</summary>
        public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, int attempts, TimeSpan delay, CancellationToken cancel)
        {
            if (attempts < 1) throw new ArgumentOutOfRangeException(nameof(attempts));
            for (int attempt = 1; ; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    return await action(cancel).ConfigureAwait(false);
                }
                catch (Exception) when (attempt < attempts && !cancel.IsCancellationRequested)
                {
                }

                await Task.Delay(delay, cancel).ConfigureAwait(false);
            }
        }
    }
}
