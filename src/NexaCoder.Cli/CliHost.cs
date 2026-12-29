using System;
using System.Collections.Generic;
using NexaCoder.Core.Config;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    /// <summary>The command-line side of <see cref="AppHost"/>: the repository, settings and session that the options select.</summary>
    internal static class CliHost
    {
        public static string ResolveRoot(CliOptions options) => AppHost.ResolveRoot(options.Root);

        /// <summary>Loads the settings, prints their warnings to stderr and applies the command-line overrides.</summary>
        public static NexaConfig LoadConfig(CliOptions options, string root, List<string>? sources = null)
        {
            sources ??= new List<string>();
            var messages = new List<string>();
            var config = AppHost.LoadConfig(root, options.ConfigPath, options.BaseUrl, sources, messages);
            foreach (var message in messages) Console.Error.WriteLine(message);

            if (options.Model is not null) config.Llm.Model = options.Model;
            if (options.MaxSteps is int steps) config.Agent.MaxSteps = steps;
            if (options.Yes)
            {
                config.AutoApprove = true;
                if (!config.AutoApprove) Console.Error.WriteLine("Warning: -y does nothing here. " + CompanyPolicy.Current.AutoApproveRefused);
            }

            return config;
        }

        /// <summary>The session to continue: -c is the most recently used one, -s takes an id or part of one.</summary>
        public static string? ResumeId(CliOptions options, string root) => AppHost.ResumeId(root, options.SessionId, options.Continue);
    }
}
