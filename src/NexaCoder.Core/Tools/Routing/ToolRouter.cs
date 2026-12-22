using System;
using System.Collections.Generic;
using System.Linq;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Core.Tools.Routing
{
    /// <summary>The tool groups of one request. They only grow while it runs.</summary>
    public sealed class RouteState
    {
        internal RouteState(string kind, IEnumerable<string> groups, bool all)
        {
            Kind = kind;
            Groups = new HashSet<string>(groups, StringComparer.OrdinalIgnoreCase);
            StartGroups = Groups.ToList();
            All = all;
        }

        /// <summary>"ask", "change", "run" or "research"; "all" when the router is off.</summary>
        public string Kind { get; }

        public IReadOnlyList<string> StartGroups { get; }

        public HashSet<string> Groups { get; }

        /// <summary>Every tool is offered, but for MCP servers with offer "onRequest", which are in <see cref="Groups"/> when they are.</summary>
        public bool All { get; internal set; }

        /// <summary>Why more tools were offered, once for each time.</summary>
        public List<string> Widened { get; } = new();
    }

    /// <summary>
    /// Chooses which tools a request is sent with (agent.router). It chooses once per request, and then only adds: a tool
    /// list that changes makes the server read the whole conversation again, so it changes at most twice while a request
    /// runs. A tool that is not offered can still be called, and that adds its group.
    /// </summary>
    public sealed class ToolRouter
    {
        /// <summary>A request this short without any sign ("계속", "try again") goes on with the tools of the one before.</summary>
        const int ShortRequest = 20;
        const int MaxListedPerServer = 10;

        readonly ToolRegistry _tools;
        readonly RouterOptions _options;

        public ToolRouter(ToolRegistry tools, RouterOptions options)
        {
            _tools = tools;
            _options = options;
        }

        public RouteState Start(string request, AgentSession session)
        {
            var last = session.LastRoute;
            RouteState state;
            if (!_options.Enabled)
            {
                if (!_tools.All.OfType<McpTool>().Any(t => t.OnRequestOnly)) return new RouteState("all", Array.Empty<string>(), all: true);
                var named = NamedServers(request).ToList();
                bool goesOn = named.Count == 0 && last is not null && request.Trim().Length < ShortRequest;
                return session.LastRoute = new RouteState("all", goesOn ? last!.Groups : named, all: true);
            }

            var route = RuleClassifier.Classify(request);
            if (!route.Found && last is not null && request.Trim().Length < ShortRequest) state = new RouteState(last.Kind, last.Groups, last.All);
            else
            {
                bool keep = last is not null && string.Equals(_options.Reroute?.Trim(), "session", StringComparison.OrdinalIgnoreCase);
                state = new RouteState(route.Kind, route.Groups.Concat(NamedServers(request)).Concat(keep ? last!.Groups : Enumerable.Empty<string>()), keep && last!.All);
            }

            session.LastRoute = state;
            return state;
        }

        public IReadOnlyList<ITool> Offered(RouteState state, AgentMode mode) =>
            _tools.ForMode(mode).Where(t => Offers(state, t)).ToList();

        public IReadOnlyList<ToolDefinition> Definitions(RouteState state, AgentMode mode) =>
            Offered(state, mode).Select(t => new ToolDefinition(t.Name, t.Description, t.Parameters)).ToList();

        bool Offers(RouteState state, ITool tool)
        {
            if (Listed(_options.NeverOffer, tool)) return false;
            var group = ToolGroups.Of(tool);
            if (tool is McpTool { OnRequestOnly: true }) return state.Groups.Contains(group) || Listed(_options.AlwaysOffer, tool);
            return state.All || tool is McpTool { AlwaysOffered: true } || group == ToolGroups.Delegate || state.Groups.Contains(group) || Listed(_options.AlwaysOffer, tool);
        }

        static bool Listed(IEnumerable<string> names, ITool tool) =>
            names.Any(n => n.Trim().Equals(tool.Name, StringComparison.OrdinalIgnoreCase) || n.Trim().Equals(ToolGroups.Of(tool), StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Offers the group of a tool too, or every tool when <paramref name="tool"/> is null or this is the second time.
        /// Returns the names that are new, for the model; empty when nothing changed.
        /// </summary>
        public IReadOnlyList<string> Widen(RouteState state, AgentMode mode, ITool? tool, string reason)
        {
            if (tool is null ? state.All : Offers(state, tool)) return Array.Empty<string>();
            var before = new HashSet<string>(Offered(state, mode).Select(t => t.Name));
            if (tool is null || state.Widened.Count > 0) state.All = true;
            if (tool is not null) state.Groups.Add(ToolGroups.Of(tool));
            var added = Offered(state, mode).Select(t => t.Name).Where(n => !before.Contains(n)).ToList();
            if (added.Count > 0) state.Widened.Add(reason);
            return added;
        }

        /// <summary>The note that names the tools that are not offered, or null.</summary>
        public string? HiddenNote(RouteState state, AgentMode mode)
        {
            if (!_options.ListHiddenTools) return null;
            var names = new List<string>();
            foreach (var group in _tools.ForMode(mode).Where(t => !Offers(state, t) && !Listed(_options.NeverOffer, t)).GroupBy(ToolGroups.Of))
            {
                var tools = group.Select(t => t.Name).ToList();
                names.AddRange(tools.Take(MaxListedPerServer));
                if (tools.Count > MaxListedPerServer) names.Add($"{tools.Count - MaxListedPerServer} more of {group.Key}");
            }

            return names.Count == 0 ? null : "Other tools, if you need them (call them by name): " + string.Join(", ", names) + ".";
        }

        /// <summary>The MCP servers a request names, itself or by one of their tools.</summary>
        IEnumerable<string> NamedServers(string request) =>
            _tools.All.OfType<McpTool>()
                .Where(t => Names(request, t.ServerName) || Names(request, t.ToolName) || Names(request, t.Name))
                .Select(ToolGroups.Of);

        static bool Names(string request, string name)
        {
            for (int i = request.IndexOf(name, StringComparison.OrdinalIgnoreCase); i >= 0 && name.Length > 0; i = request.IndexOf(name, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                // A whole word; a Korean particle may follow ("github에서").
                if (!IsWord(request, i - 1) && !IsWord(request, i + name.Length)) return true;
            }

            return false;
        }

        static bool IsWord(string s, int i) => i >= 0 && i < s.Length && s[i] < 128 && (char.IsLetterOrDigit(s[i]) || s[i] == '_');
    }
}
