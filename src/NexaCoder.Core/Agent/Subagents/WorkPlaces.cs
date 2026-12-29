using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>A piece of work that a subagent could do, for the question where it is to be done.</summary>
    public sealed class SubagentOffer
    {
        public SubagentOffer(SubagentKind kind, string task, string reason, bool byModel)
        {
            Kind = kind;
            Task = task;
            Reason = reason;
            ByModel = byModel;
        }

        public SubagentKind Kind { get; }

        public string Task { get; }

        /// <summary>Why it is asked: "This conversation already fills 43% of the context...".</summary>
        public string Reason { get; }

        /// <summary>The model wants to hand over a part of its work; false for a whole request of the user.</summary>
        public bool ByModel { get; }
    }

    /// <param name="Subagent">False: in this conversation.</param>
    /// <param name="Always">Not asked again in this project.</param>
    public sealed record SubagentChoice(bool Subagent, bool Always = false);

    /// <summary>A front end that can ask the user where a piece of work is to be done.</summary>
    public interface ISubagentChooser
    {
        Task<SubagentChoice> ChooseAsync(SubagentOffer offer, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Where work goes that a subagent could do: this conversation or a subagent. The setting agent.subagent.offer decides;
    /// "ask", the default, asks the user, whose "always" is kept with the project's other "Always" answers (/permissions).
    /// </summary>
    public sealed class WorkPlaces
    {
        public const string Ask = "ask";
        public const string Here = "here";
        public const string Subagent = "subagent";

        readonly NexaConfig _config;
        readonly ISubagentChooser? _chooser;
        readonly PermissionEngine _answers;

        /// <param name="answers">Keeps the "always" answers.</param>
        public WorkPlaces(NexaConfig config, PermissionEngine answers, ISubagentChooser? chooser = null)
        {
            _config = config;
            _chooser = chooser;
            _answers = answers;
        }

        /// <summary>False for a run nobody watches, such as 'nexacoder run': the question would hold it up.</summary>
        public bool MayAsk { get; set; } = true;

        /// <summary>The setting, or null when it is none of the three.</summary>
        public static string? Setting(string? offer) =>
            new[] { Ask, Here, Subagent }.FirstOrDefault(name => name.Equals((offer ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>What was settled for good, by the setting or an "always" answer; null: the user is asked.</summary>
        public bool? Settled
        {
            get
            {
                if (Setting(_config.Agent.Subagent.Offer) is { } setting && setting != Ask) return setting == Subagent;
                return _answers.Approvals.LastOrDefault(a => a.Action == Approval.WorkPlaceAction) is { } answer ? answer.Resource == Subagent : (bool?)null;
            }
        }

        /// <summary>Whether the user would be asked now.</summary>
        public bool WouldAsk => Settled is null && _chooser is not null && MayAsk;

        /// <summary>Whether a subagent does it. Without anyone to ask, the model gets what it asked for and a request stays here.</summary>
        public async Task<bool> InSubagentAsync(SubagentOffer offer, CancellationToken cancellationToken)
        {
            if (Settled is { } settled) return settled;
            if (_chooser is null || !MayAsk) return offer.ByModel;
            var choice = await _chooser.ChooseAsync(offer, cancellationToken);
            if (choice.Always) _answers.RememberWorkPlace(choice.Subagent ? Subagent : Here);
            return choice.Subagent;
        }
    }
}
