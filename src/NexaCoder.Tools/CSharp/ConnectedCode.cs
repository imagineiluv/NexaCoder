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
        const int MaxDeciding = 2;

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
            if (Sources(index, context, file, cancellationToken) is not { } sources) return null;
            var others = Others(context, sources, file);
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

            // For a bug the condition is where the wrong value shows, and the cause is where it gets it. An 8B model found the condition and changed the code around it; the list
            // above stands under the class of the property, which it had no reason to open.
            if (IsBug(context))
            {
                int said = lines.Count;
                foreach (var (name, owner, line) in Deciding(root).Where(d => d.Line >= first && d.Line <= last).GroupBy(d => d.Name).Select(g => g.First()))
                {
                    if (lines.Count >= said + MaxDeciding) break;
                    if (Declarations(e => e.Name == name && e.Kind is "property" or "field") != 1 || index.Entries(file).Any(e => e.Name == name)) continue;
                    if (owner is not null && Declarations(e => e.IsType && e.Name == owner) > 0) continue; // OrderStatus.Paid, not invoice.Paid
                    var places = Places(f => index.Links(f).Sets, name);
                    if (places.Count <= MaxPlaces) Add($"- {name}, which line {line} depends on, is set in ", places); // set all over the code: then no place says much
                }
            }

            foreach (var sent in CodeLinks.Collect(root).Sends.Where(s => s.Line >= first && s.Line <= last).GroupBy(s => s.Name))
            {
                if (Declarations(e => e.IsType && e.Name == sent.Key) != 1) continue;
                var takers = Takers(sent.Key);
                Add($"- {sent.Key}, sent here, goes to ", takers.Where(t => others.Contains(t.File) && sent.Any(s => Reaches(s, t.Method, takers))).Select(t => t.Place).ToList());
            }

            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.ParameterList.Parameters.Count == 1 && Shown(m)))
            {
                var name = method.ParameterList.Parameters[0].Type?.ToString().Split('.').Last() ?? "";
                if (Declarations(e => e.IsType && e.Name == name) != 1) continue;
                if (Places(f => index.Links(f).Sends, name).Count == 0) continue;
                var takers = Takers(name);
                Add($"- {method.Identifier.ValueText} gets its {name} from ", Places(f => index.Links(f).Sends.Where(s => Reaches(s, method.Identifier.ValueText, takers)).ToList(), name));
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

            List<string> Places(Func<string, IReadOnlyList<CodeLinks.Link>> links, string name) => PlacesIn(context, others, links, name);

            // order.Add(new OrderLine(...)) goes to the Add that takes one, and to no other method; what goes to a method of another kind, as Publish(object), can come out anywhere.
            static bool Reaches(CodeLinks.Link sent, string method, List<(string Method, string File, string Place)> takers) =>
                sent.To is null || sent.To == method || !takers.Any(t => t.Method == sent.To);

            List<(string Method, string File, string Place)> Takers(string name)
            {
                var takes = new Regex(@"[(,]\s*(?:in\s+)?(?:\w+\.)*" + Regex.Escape(name) + @"\s+\w+\s*[,)=]", RegexOptions.CultureInvariant);
                return sources.SelectMany(f => index.Entries(f).Where(e => e.Kind == "method" && e.Signature.Contains(name) && takes.IsMatch(e.Signature))
                    .Select(e => (e.Name, f, $"{e.Container.Split('.').Last()}.{e.Name} ({context.Display(f)}:{e.Line})"))).ToList();
            }

            void Add(string start, List<string> places)
            {
                if (places.Count == 0) return;
                lines.Add(start + string.Join(", ", places.Take(MaxPlaces)) + (places.Count > MaxPlaces ? $" and {places.Count - MaxPlaces} more places" : ""));
            }
        }

        /// <summary>
        /// After a change of a statement that sets a property, for a bug: where else it is set, when the model has not read that file yet. An 8B model that knew both places changed
        /// the first one of the list, never opened the other one, where the mistake was, and said that all is well.
        /// </summary>
        public static string? SetElsewhere(SymbolIndex index, ToolContext context, string file, string before, string after, CancellationToken cancellationToken)
        {
            if (!IsBug(context)) return null;
            var (old, now) = (Sets(before), Sets(after));
            var changed = now.Except(old).Concat(old.Except(now)).Select(s => s.Name).Distinct().ToList();
            if (changed.Count == 0 || Sources(index, context, file, cancellationToken) is not { } sources) return null;
            var others = Others(context, sources, file).Where(f => !context.Tracker.HasRead(f)).ToList();
            foreach (var name in changed)
            {
                if (sources.Sum(f => index.Entries(f).Count(e => e.Name == name && e.Kind is "property" or "field")) != 1) continue;
                var places = PlacesIn(context, others, f => index.Links(f).Sets, name);
                if (places.Count is 0 or > MaxPlaces) continue; // set all over the code: then no place says much
                context.Stats.Count(AgentStats.EditSetElsewhere);
                return $"{name} is also set in {string.Join(", ", places)}, and you have not read {(places.Count == 1 ? "that" : "those")} yet. The cause can be there: read {(places.Count == 1 ? "it" : "them")} before you go on.";
            }

            return null;

            List<(string Name, string Line)> Sets(string text)
            {
                var lines = text.Split('\n');
                return CodeLinks.Collect(CSharpStructure.Parse(text).GetRoot(cancellationToken)).Sets.Select(s => (s.Name, lines[s.Line - 1].Trim())).ToList();
            }
        }

        static bool IsBug(ToolContext context) => context.Request.Length > 0 && Recipes.KindOf(context.Request) == Recipes.Bug;

        static List<string>? Sources(SymbolIndex index, ToolContext context, string file, CancellationToken cancellationToken)
        {
            var sources = context.Walker.EnumerateFiles(context.Root).Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && context.Permissions.Evaluate("read", context.Display(f)) == PermissionEffect.Allow).Take(MaxSources + 1).ToList();
            if (sources.Count > MaxSources || !sources.Contains(file, PathUtil.Comparer)) return null;
            var compiled = CompiledFiles.Of(context);
            if (!compiled.IsLeftOut(file)) sources.RemoveAll(compiled.IsLeftOut);
            index.Refresh(sources, context.Limits.MaxFileBytes, cancellationToken);
            return sources;
        }

        static List<string> Others(ToolContext context, List<string> sources, string file) =>
            sources.Where(f => !PathUtil.Comparer.Equals(f, file) && !RequestMap.IsAside(context.Display(f)) && context.Permissions.Evaluate("read", context.Display(f)) == PermissionEffect.Allow).ToList();

        static List<string> PlacesIn(ToolContext context, List<string> files, Func<string, IReadOnlyList<CodeLinks.Link>> links, string name) =>
            files.SelectMany(f => links(f).Where(l => l.Name == name).GroupBy(l => l.Member).Select(g => $"{g.Key} ({context.Display(f)}:{g.First().Line})")).ToList();

        /// <summary>The members of other objects that a condition reads: customer.DueDate in "customer.DueDate &lt; now", not order.Lines in order.Lines.Count.</summary>
        static IEnumerable<(string Name, string? Owner, int Line)> Deciding(SyntaxNode root)
        {
            foreach (var access in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                if (access.Parent is InvocationExpressionSyntax called && called.Expression == access) continue;
                if (access.Ancestors().TakeWhile(a => a is not (StatementSyntax or MemberDeclarationSyntax or AnonymousFunctionExpressionSyntax or ArgumentSyntax)).Any(IsTest) ||
                    access.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault() is { } branch && branch.Condition.Span.Contains(access.Span))
                {
                    yield return (access.Name.Identifier.ValueText, (access.Expression as IdentifierNameSyntax)?.Identifier.ValueText, access.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                }
            }

            static bool IsTest(SyntaxNode node) => node is IsPatternExpressionSyntax || node.Kind() is SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression or
                SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression;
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
