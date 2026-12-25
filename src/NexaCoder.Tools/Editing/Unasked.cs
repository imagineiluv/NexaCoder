using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// Compile errors in a member that nobody asked for. An 8B model wrote a class again to change the type of one field, and added CreateOrder from its memory of
    /// other programs. For the last 20 of its 35 steps it looked for the GetCustomer that CreateOrder calls, and never thought of taking CreateOrder out.
    /// </summary>
    static class Unasked
    {
        /// <summary>A request that asks for a member may well not say its name.</summary>
        static readonly Regex AsksForMember = new(@"메서드|메소드|함수|기능|속성|프로퍼티|필드|생성자|버튼|명령|이벤트|테스트|\b(?:methods?|functions?|propert(?:y|ies)|features?|fields?|constructors?|buttons?|commands?|events?|tests?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex ErrorLine = new(@"^\s*line (?<line>\d+): CS\d{4}", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>The note for errors as the check lists them ("  line 20: CS1061 ..."), or null.</summary>
        public static string? InErrors(ToolContext context, string fullPath, string errors) =>
            InLines(context, fullPath, ErrorLine.Matches(errors).Cast<Match>().Select(m => int.Parse(m.Groups["line"].Value)).ToList());

        /// <summary>When a line with an error is in a member that this request added, that nothing uses, and that the request does not speak of: that it can go. Otherwise null.</summary>
        public static string? InLines(ToolContext context, string fullPath, IReadOnlyCollection<int> lines)
        {
            if (lines.Count == 0 || context.Request.Length == 0 || AsksForMember.IsMatch(context.Request) || !SyntaxChecker.IsCSharp(fullPath)) return null;
            var first = context.Backups.Changes.FirstOrDefault(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, fullPath));
            if (first?.Backup is not { } backup || !File.Exists(backup) || !File.Exists(fullPath)) return null;
            try
            {
                var text = TextFile.Read(fullPath).Text;
                var before = new HashSet<string>(CSharpStructure.Collect(CSharpStructure.Parse(TextFile.Read(backup).Text)).Select(s => s.QualifiedName), StringComparer.Ordinal);
                var members = CSharpStructure.Collect(CSharpStructure.Parse(text));
                if (members.Any(m => m.Node is MethodDeclarationSyntax method && RelatedTests.IsTest(method))) return null; // nothing calls a test
                foreach (var member in members)
                {
                    if (member.Node is not MethodDeclarationSyntax { ExplicitInterfaceSpecifier: null } method || before.Contains(member.QualifiedName) || !before.Contains(member.Container)) continue;
                    if (method.Modifiers.Any(m => m.Kind() == SyntaxKind.OverrideKeyword) || context.Request.IndexOf(member.Name, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var inside = lines.Where(l => member.StartLine <= l && l <= member.EndLine).Distinct().OrderBy(l => l).ToList();
                    if (inside.Count == 0 || IsNamed(context, member.Name, text)) continue;
                    context.Stats.Count(AgentStats.EditUnasked);
                    return $"{(inside.Count == 1 ? $"The error in line {inside[0]} is" : $"The errors in lines {string.Join(", ", inside)} are")} in {member.Name}. This request added {member.Name}: it was not there before, nothing calls it, and the request does not speak of it. " +
                           $"Unless the request needs it, do not repair it: take {member.Name} out again (lines {member.StartLine} to {member.EndLine}).";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // only a hint
            }

            return null;
        }

        /// <summary>Whether the name is anywhere but in its declaration: in this file, or in another one that this request changed.</summary>
        static bool IsNamed(ToolContext context, string name, string text)
        {
            var word = new Regex($@"\b{Regex.Escape(name)}\b", RegexOptions.CultureInvariant);
            if (word.Matches(text).Count > 1) return true;
            var others = context.Backups.Changes.Where(c => c.Turn == context.Backups.CurrentTurn).Select(c => c.Target).Distinct(PathUtil.Comparer).Where(File.Exists);
            return others.Sum(f => word.Matches(TextFile.Read(f).Text).Count) > 1;
        }
    }
}
