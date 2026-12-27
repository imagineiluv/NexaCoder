using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools
{
    /// <summary>
    /// skill: opens a skill, a part of it or a file that comes with it. Its description names the skills there are. It is offered while there
    /// is something the model may have to open itself (<see cref="Skills.ToOpen"/>).
    /// </summary>
    public sealed class SkillTool : ITool, IToolProvider
    {
        const int SmallWindowChars = 3000;

        readonly Skills _skills;
        readonly NexaConfig _config;

        public SkillTool(Skills skills, NexaConfig config)
        {
            _skills = skills;
            _config = config;
        }

        public IReadOnlyList<ITool> Tools => _skills.ToOpen(_config).Count > 0 ? new ITool[] { this } : Array.Empty<ITool>();

        public string Name => "skill";

        public string Description =>
            "Open a skill: a guide with the rules for one kind of work. When one of these is about the request and its text is not in the conversation yet, open it before you start:" +
            SkillReader.Catalog(_skills.ToOpen(_config), Skills.IsSmall(_config));

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("name", Schema.String("The name of the skill."), true),
            ("part", Schema.String("The title of one of its parts, or a file that comes with it. Leave it out for the skill itself."), false),
            ("offset", Schema.Integer("Character to start from, for the rest of a long text (default 0)."), false));

        public string Summarize(ToolArgs args) => "skill " + (args.GetString("name") ?? "") + (args.GetString("part") is { Length: > 0 } part ? $" [{part}]" : "") + (args.GetInt("offset") is int o && o > 0 ? $" from {o}" : "");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            int most = Skills.IsSmall(_config) ? Math.Min(SmallWindowChars, context.Limits.ReadMaxBytes) : context.Limits.ReadMaxBytes;
            var (text, error) = await SkillReader.ReadAsync(_skills, _config, args.RequireString("name"), args.GetString("part"), args.GetInt("offset") ?? 0, most, context, cancellationToken);
            return text is null ? ToolResult.Error(error) : ToolResult.Ok(text);
        }
    }
}
