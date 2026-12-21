using System;

namespace Checksum
{
    internal static class Program
    {
        private static void Main()
        {
            uint state = 2463534242;
            ulong sum = 0;
            for (int i = 0; i < 5000; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                sum += state % 1000;
            }

            Console.WriteLine("checksum: " + sum);
        }
    }
}
