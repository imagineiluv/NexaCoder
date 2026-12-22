using System;

namespace Depot.Core
{
    /// <summary>A business rule was broken. The code is stable and shown to other systems; the message is for people.</summary>
    public class DomainException : Exception
    {
        public DomainException(string code, string message) : base(message) => Code = code;

        public string Code { get; }
    }
}
