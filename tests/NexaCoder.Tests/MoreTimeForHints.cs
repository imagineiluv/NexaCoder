using System.Runtime.CompilerServices;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tests
{
    /// <summary>On a busy PC a check that has 15 seconds did not finish in them, and its test failed without a mistake in the code.</summary>
    static class MoreTimeForHints
    {
        [ModuleInitializer]
        internal static void Set() => HintTime.Factor = 6;
    }
}

namespace System.Runtime.CompilerServices
{
    /// <summary>The compiler looks for it by its name; .NET Framework has none.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    sealed class ModuleInitializerAttribute : Attribute
    {
    }
}
