using System;
using System.Collections.Generic;
using Depot.Core;

namespace Depot.Notifications
{
    public sealed record Message(DateTime At, string To, string Subject, string Body);

    /// <summary>Messages waiting to be sent. The mail program empties it every minute.</summary>
    public sealed class Outbox
    {
        readonly List<Message> _messages = new();
        readonly IClock _clock;

        public Outbox(IClock clock) => _clock = clock;

        public IReadOnlyList<Message> Messages => _messages;

        public void Add(string to, string subject, string body)
        {
            if (to.Length > 0) _messages.Add(new Message(_clock.Now, to, subject, body));
        }
    }
}
