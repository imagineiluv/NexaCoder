using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The lines under a C# file the model reads that say what the file itself does not show: where else its properties are
    /// set, and who takes the events it sends (agent.connectedCode). A small model reads the class with the wrong value again
    /// and again, and does not ask who sets it. One step along the graph, as RepoGraph and CoSIL do for finding a fault.
    /// </summary>
    public static class ConnectedCode
    {
        const string Header = "[connected code, found by NexaCoder]";
        const int MaxSources = 5000;
        const int MaxLines = 6;
        const int MaxPlaces = 4;

        public static bool IsOn(NexaConfig config) => (config.Agent.ConnectedCode ?? "").Trim().ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => ModelProfile.For(config).GuidedHints,
        };

        /// <param name="first">Only for the declarations and statements in these lines: what the model was shown.</param>
        /// <returns>Null when the lines have nothing to do with other files.</returns>
        public static string? Describe(SymbolIndex index, ToolContext context, string file, string text, int first, int last, CancellationToken cancellationToken)
        {
            var sources = context.Walker.EnumerateFiles(context.Root).Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && context.Permissions.Evaluate("read", context.Display(f)) == PermissionEffect.Allow).Take(MaxSources + 1).ToList();
            if (sources.Count > MaxSources || !sources.Contains(file, PathUtil.Comparer)) return null;
            var compiled = CompiledFiles.Of(context);
            if (!compiled.IsLeftOut(file)) sources.RemoveAll(compiled.IsLeftOut);
            index.Refresh(sources, context.Limits.MaxFileBytes, cancellationToken);
            var others = sources.Where(f => !PathUtil.Comparer.Equals(f, file) && !RequestMap.IsAside(context.Display(f)) &&
                                            context.Permissions.Evaluate("read", context.Display(f)) == PermissionEffect.Allow).ToList();
            var root = CSharpStructure.Parse(text).GetRoot(cancellationToken);
            var lines = new List<string>();

            foreach (var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>().Where(p => Shown(p) &&
                p.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)) &&
                (p.AccessorList is null || !p.AccessorList.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) && a.Modifiers.Count == 0))))
            {
                var name = property.Identifier.ValueText;
                if (Declarations(e => e.Name == name && e.Kind is "property" or "field") != 1) continue;
                var owner = property.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                if (owner is null) continue;
                var setters = property.AccessorList?.Accessors.Any(a => a.IsKind(SyntaxKind.InitAccessorDeclaration)) == true ? "init-only" : "no public setter";
                var mutators = owner.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Modifiers.Any(t => t.IsKind(SyntaxKind.PublicKeyword)) &&
                    m.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierNameSyntax id && id.Identifier.ValueText == name ||
                        a.Left is MemberAccessExpressionSyntax access && access.Expression is ThisExpressionSyntax && access.Name.Identifier.ValueText == name))
                    .Take(2).Select(m => $"{owner.Identifier.ValueText}.{m.Identifier.ValueText}{m.ParameterList} ({context.Display(file)}:{m.GetLocation().GetLineSpan().StartLinePosition.Line+1})").ToList();
                var sites = Places(f => index.Links(f).Sets, name);
                if (mutators.Count == 0 && sites.Count == 0) continue;
                lines.Add($"- {owner.Identifier.ValueText}.{name}: {setters}; do not invent a setter. " +
                    (mutators.Count > 0 ? "Existing methods assigning this property: " + string.Join(", ", mutators) + ". " : "") +
                    (sites.Count > 0 ? "Other same-name assignment sites (inspect, syntax-only): " + string.Join(", ", sites.Take(2)) + "." : ""));
            }

            foreach (var name in Settable(root).Where(s => Shown(s.Node)).Select(s => s.Name).Distinct())
            {
                // By name only: when two types have a member of this name, who sets which is not known.
                if (Declarations(e => e.Name == name && e.Kind is "property" or "field") > 1) continue;
                Add($"- {name} is set in ", Places(f => index.Links(f).Sets, name));
            }

            foreach (var name in CodeLinks.Collect(root).Sends.Where(s => s.Line >= first && s.Line <= last).Select(s => s.Name).Distinct())
            {
                if (Declarations(e => e.IsType && e.Name == name) != 1) continue;
                Add($"- {name}, sent here, goes to ", Takers(name));
            }

            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.ParameterList.Parameters.Count == 1 && Shown(m)))
            {
                var name = method.ParameterList.Parameters[0].Type?.ToString().Split('.').Last() ?? "";
                if (Declarations(e => e.IsType && e.Name == name) != 1) continue;
                Add($"- {method.Identifier.ValueText} gets its {name} from ", Places(f => index.Links(f).Sends, name));
            }

            if (lines.Count == 0) return null;
            context.Stats.Count(AgentStats.ReadConnected);
            return Header + "\n" + string.Join("\n", lines.Take(MaxLines));

            bool Shown(SyntaxNode node)
            {
                var span = node.GetLocation().GetLineSpan();
                return span.StartLinePosition.Line + 1 >= first && span.StartLinePosition.Line + 1 <= last;
            }

            int Declarations(Func<SymbolIndex.Entry, bool> which) => sources.Sum(f => index.Entries(f).Count(which));

            List<string> Places(Func<string, IReadOnlyList<CodeLinks.Link>> links, string name) =>
                others.SelectMany(f => links(f).Where(l => l.Name == name).GroupBy(l => l.Member).Select(g => $"{g.Key} ({context.Display(f)}:{g.First().Line})")).ToList();

            List<string> Takers(string name)
            {
                var takes = new Regex(@"[(,]\s*(?:in\s+)?(?:\w+\.)*" + Regex.Escape(name) + @"\s+\w+\s*[,)=]", RegexOptions.CultureInvariant);
                return others.SelectMany(f => index.Entries(f).Where(e => e.Kind == "method" && takes.IsMatch(e.Signature))
                    .Select(e => $"{e.Container.Split('.').Last()}.{e.Name} ({context.Display(f)}:{e.Line})")).ToList();
            }

            void Add(string start, List<string> places)
            {
                if (places.Count == 0) return;
                lines.Add(start + string.Join(", ", places.Take(MaxPlaces)) + (places.Count > MaxPlaces ? $" and {places.Count - MaxPlaces} more places" : ""));
            }
        }

        /// <summary>The properties and fields other code can set.</summary>
        static IEnumerable<(string Name, SyntaxNode Node)> Settable(SyntaxNode root)
        {
            foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                if (member is PropertyDeclarationSyntax { AccessorList: { } accessors } property && !Private(property.Modifiers) &&
                    accessors.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) && !Private(a.Modifiers)))
                {
                    yield return (property.Identifier.ValueText, property);
                }
                else if (member is FieldDeclarationSyntax field && field.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.InternalKeyword)) &&
                         !field.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword) || m.IsKind(SyntaxKind.ConstKeyword)))
                {
                    foreach (var variable in field.Declaration.Variables) yield return (variable.Identifier.ValueText, field);
                }
            }
        }

        static bool Private(SyntaxTokenList modifiers) => modifiers.Any(m => m.IsKind(SyntaxKind.PrivateKeyword));
    }
}
