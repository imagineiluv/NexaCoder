using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Names in WPF XAML that the build accepts whatever they are. A binding to a property that does not exist shows nothing and says nothing;
    /// a StaticResource that is not found ends the program when the window opens. This compares them with the code and with the other XAML files,
    /// and stays silent where a name can come from somewhere it does not see.
    /// </summary>
    internal static class XamlNames
    {
        const string X = "http://schemas.microsoft.com/winfx/2006/xaml";
        internal const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        const string Designer = "http://schemas.microsoft.com/expression/blend/2008";
        const int MaxShown = 5;
        const int MaxFiles = 1000;

        // What the elements of a group, an error, a dictionary or a list have: bound to without the type's name being anywhere in the code.
        static readonly HashSet<string> Usual = new(StringComparer.Ordinal) { "Count", "Length", "Key", "Value", "Name", "Items", "ItemCount", "ErrorContent", "CurrentItem", "IsEmpty" };

        // Data whose columns or members are named at run time.
        static readonly string[] NamedAtRunTime = { "DataTable", "DataView", "DataSet", "DataRow", "ExpandoObject", "DynamicObject", "ICustomTypeDescriptor", "TypeDescriptionProvider", " dynamic ", "DevExpress" };

        /// <summary>A problem; two with the same key are the same one, wherever the line is.</summary>
        sealed record Problem(string Key, int Line, string Text);

        sealed class Markup
        {
            public string Name = "";
            public string? First;
            public readonly Dictionary<string, string> Named = new(StringComparer.Ordinal);

            /// <summary>An argument; "" when another markup extension gives it.</summary>
            public string? Get(string name) => Named.TryGetValue(name, out var value) ? value : null;
        }

        public static bool IsXaml(string path) => path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The names of a WPF file that lead nowhere and that <paramref name="before"/> did not have, as lines for the model; null when there are none.
        /// </summary>
        /// <param name="only">Not null: only bindings to these names, whatever the file had before.</param>
        public static string? Check(SemanticWorkspace.Snapshot snapshot, string root, string file, string? before, string text, IReadOnlyCollection<string>? only = null)
        {
            var project = snapshot.Projects.Where(p => PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).FirstOrDefault();
            if (project is null || !IsWpf(project) || Parse(text) is not { Root: { } } now || now.Root.Name.NamespaceName != Presentation) return null;
            var names = new Names(snapshot, project);
            var resources = new Resources(snapshot, root, file);
            var found = Problems(now, names, resources).ToList();
            if (only is not null) found.RemoveAll(p => !only.Any(n => p.Key == "binding " + n));
            else if (before is not null && found.Count > 0 && Parse(before) is { Root: { } } old)
            {
                var known = new HashSet<string>(Problems(old, names, resources).Select(p => p.Key), StringComparer.Ordinal);
                found.RemoveAll(p => known.Contains(p.Key));
            }

            found = found.GroupBy(p => p.Key, StringComparer.Ordinal).Select(g => g.First()).OrderBy(p => p.Line).ToList();
            if (found.Count == 0) return null;
            var lines = found.Take(MaxShown).Select(p => $"  line {p.Line}: {p.Text}").ToList();
            if (found.Count > MaxShown) lines.Add($"  ... and {found.Count - MaxShown} more");
            return string.Join("\n", lines);
        }

        internal static bool IsWpf(ProjectInfo project)
        {
            try
            {
                var text = TextFile.Read(project.Path).Text;
                return text.IndexOf("PresentationFramework", StringComparison.OrdinalIgnoreCase) >= 0 || Regex.IsMatch(text, @"<UseWPF>\s*true\s*<", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        internal static XDocument? Parse(string text)
        {
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                return XDocument.Load(reader, LoadOptions.SetLineInfo);
            }
            catch (XmlException)
            {
                return null;
            }
        }

        /// <summary>
        /// Triggers of a style that change nothing, because the element has the value itself and that wins. An 8B model gave a message Visibility="Collapsed" and a style that
        /// shows it when there are no orders: the message never shows.
        /// </summary>
        static IEnumerable<Problem> Overruled(IReadOnlyList<XElement> elements)
        {
            foreach (var style in elements.Where(e => e.Name.LocalName == "Style" && e.Name.NamespaceName == Presentation))
            {
                var target = TypeName(style.Attribute("TargetType")?.Value);
                var key = style.Attribute(XName.Get("Key", X))?.Value;
                var users = (style.Parent is { } parent && parent.Name.LocalName.EndsWith(".Style", StringComparison.Ordinal) ? new[] { parent.Parent! }
                    : key is not null && !key.StartsWith("{", StringComparison.Ordinal) ? elements.Where(e => StyleOf(e) is { } used && Regex.IsMatch(used, @"^\{\w+Resource\s+(?:ResourceKey\s*=\s*)?" + Regex.Escape(key) + @"\s*\}$"))
                    : style.Parent is { } place && place.Name.LocalName.EndsWith("Resources", StringComparison.Ordinal) && place.Parent is { } owner
                        ? owner.Descendants().Where(e => e.Name.LocalName == target && StyleOf(e) is null && !e.Elements().Any(c => c.Name.LocalName == target + ".Style") && !e.Ancestors().TakeWhile(a => a != owner).Any(a => a.Name.LocalName.EndsWith("Template", StringComparison.Ordinal)))
                    : Enumerable.Empty<XElement>()).ToList();
                var triggers = style.Elements().Where(e => e.Name.LocalName == "Style.Triggers").Elements().SelectMany(t => t.DescendantsAndSelf().Where(s => s.Name.LocalName == "Setter" && s.Attribute("TargetName") is null));
                foreach (var set in triggers.Select(s => (Line: LineOf(s), Property: s.Attribute("Property")?.Value ?? "", Value: s.Attribute("Value")?.Value)).GroupBy(s => s.Property).Select(g => g.First()))
                {
                    var property = set.Property.StartsWith(target + ".", StringComparison.Ordinal) ? set.Property.Substring(target.Length + 1) : set.Property;
                    foreach (var user in users.Where(u => property.Length > 0 && u.Attribute(property) is not null))
                    {
                        var own = user.Attribute(property)!;
                        var type = user.Name.LocalName;
                        var name = user.Attribute(XName.Get("Name", X))?.Value ?? user.Attribute("Name")?.Value;
                        var setter = $"<Setter Property=\"{property}\" Value=\"{own.Value}\" />";
                        yield return new Problem($"overruled {name ?? type} {property}", LineOf(own),
                            $"{type}{(name is null ? "" : " " + name)} has {property}=\"{own.Value}\" itself, and that wins over the trigger in line {set.Line}: it never becomes {(set.Value is null ? "another value" : $"\"{set.Value}\"")}. " +
                            $"Take {property} out of the {type}, and " + (users.Count == 1
                                ? $"put {setter} into the style, before <Style.Triggers>."
                                : $"give it a style of its own: <{type}.Style><Style TargetType=\"{type}\">{setter}<Style.Triggers>...</Style.Triggers></Style></{type}.Style>. The one here is for {users.Count} elements."));
                    }
                }
            }

            static string? StyleOf(XElement element) => element.Attribute("Style")?.Value.Trim();

            // "TextBlock" and "{x:Type TextBlock}"
            static string TypeName(string? value) => value is null ? "" : Regex.Match(value, @"^\s*(?:\{x:Type\s+)?(?:\w+:)?(\w+)").Groups[1].Value;
        }

        static IEnumerable<Problem> Problems(XDocument document, Names names, Resources resources)
        {
            var elements = document.Root!.DescendantsAndSelf().ToList();
            var named = new HashSet<string>(elements.SelectMany(e => new[] { e.Attribute(XName.Get("Name", X))?.Value, e.Attribute("Name")?.Value }).Where(n => n is not null)!, StringComparer.Ordinal);
            bool isDictionary = document.Root.Name.LocalName == "ResourceDictionary";
            foreach (var element in elements)
            {
                if (element.Name.LocalName == "Binding" && !element.Elements().Any(e => e.Name.LocalName.StartsWith("Binding.", StringComparison.Ordinal)))
                {
                    var binding = new Markup { Name = "Binding" };
                    foreach (var a in element.Attributes()) binding.Named[a.Name.LocalName] = a.Value.StartsWith("{", StringComparison.Ordinal) ? "" : a.Value;
                    if (OfBinding(binding, LineOf(element)) is { } wrong) yield return wrong;
                }

                foreach (var attribute in element.Attributes())
                {
                    if (attribute.IsNamespaceDeclaration || attribute.Name.NamespaceName == Designer || !attribute.Value.StartsWith("{", StringComparison.Ordinal) || attribute.Value.StartsWith("{}", StringComparison.Ordinal)) continue;
                    var all = new List<Markup>();
                    Read(attribute.Value, 0, all);
                    foreach (var markup in all)
                    {
                        var problem = markup.Name switch
                        {
                            "Binding" => OfBinding(markup, LineOf(attribute)),
                            "StaticResource" or "DynamicResource" => resources.Problem(document, element, attribute, markup.Name, markup.Get("ResourceKey") ?? markup.First ?? "", LineOf(attribute)),
                            _ => null,
                        };
                        if (problem is not null) yield return problem;
                    }
                }
            }

            foreach (var problem in resources.Order(document)) yield return problem;
            foreach (var problem in Overruled(elements)) yield return problem;
            foreach (var (key, line, text) in XamlChildren.Misplaced(document.Root)) yield return new Problem(key, line, text);

            Problem? OfBinding(Markup binding, int line)
            {
                if (binding.Get("ElementName") is { } target)
                {
                    if (target.Length == 0 || isDictionary) return null;
                    if (named.Contains(target))
                    {
                        // The root element is an object of the class behind the file: "{Binding Label, ElementName=Root}" in a control.
                        var root = document.Root!;
                        bool isRoot = (root.Attribute(XName.Get("Name", X)) ?? root.Attribute("Name"))?.Value == target;
                        return isRoot && root.Attribute(XName.Get("Class", X))?.Value is { } type ? names.OfClass(type, binding.Get("Path") ?? binding.First ?? "", line) : null;
                    }

                    return new Problem("element " + target, line, $"ElementName={target}: no element of this file has that x:Name, so the binding shows nothing.{Similar(target, named)}");
                }

                if (binding.Get("Source") is not null || binding.Get("RelativeSource") is not null || binding.Get("XPath") is not null) return null;
                return names.Problem(binding.Get("Path") ?? binding.First ?? "", line);
            }
        }

        static int LineOf(IXmlLineInfo at) => at.HasLineInfo() ? at.LineNumber : 1;

        static string Similar(string name, IEnumerable<string> candidates)
        {
            var close = NameSimilarity.Closest(name, candidates.Where(c => c != name));
            return close.Count == 0 ? "" : " Similar: " + string.Join(", ", close) + ".";
        }

        /// <summary>Reads the markup extension that begins at <paramref name="i"/>, and those inside it, into the list. The result is the place behind it.</summary>
        static int Read(string s, int i, List<Markup> all)
        {
            var markup = new Markup();
            all.Add(markup);
            int start = ++i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('}' or ',' or '{')) i++;
            markup.Name = s.Substring(start, i - start);
            int colon = markup.Name.IndexOf(':');
            if (colon >= 0) markup.Name = markup.Name.Substring(colon + 1) is "Binding" or "StaticResource" or "DynamicResource" ? markup.Name : markup.Name.Substring(colon + 1);
            string? name = null;
            bool nested = false;
            var value = new StringBuilder();

            void Put()
            {
                var text = nested ? "" : value.ToString().Trim();
                if (name is not null) markup.Named[name] = text;
                else if (nested || text.Length > 0) markup.First ??= text;
                name = null;
                nested = false;
                value.Clear();
            }

            while (i < s.Length)
            {
                char c = s[i];
                switch (c)
                {
                    case '{':
                        i = Read(s, i, all);
                        nested = true;
                        continue;
                    case '}':
                        Put();
                        return i + 1;
                    case ',':
                        Put();
                        break;
                    case '=' when name is null:
                        name = value.ToString().Trim();
                        value.Clear();
                        break;
                    case '\'':
                        int end = s.IndexOf('\'', i + 1);
                        if (end < 0) end = s.Length;
                        value.Append(s, i + 1, end - i - 1);
                        i = end;
                        break;
                    case '\\' when i + 1 < s.Length:
                        value.Append(s[++i]);
                        break;
                    default:
                        value.Append(c);
                        break;
                }

                i++;
            }

            Put();
            return i;
        }

        /// <summary>What the code of the project, and of the projects it uses, has for a binding.</summary>
        sealed class Names
        {
            static readonly Regex Segment = new(@"^(?<name>[\p{L}_]\w*)(?<index>\[[^\]]*\])?$", RegexOptions.CultureInvariant);

            readonly SemanticWorkspace.Snapshot _snapshot;
            readonly ProjectInfo _project;
            readonly Dictionary<string, Problem?> _paths = new(StringComparer.Ordinal);
            List<CSharpCompilation>? _compilations;
            List<ProjectInfo> _used = new();
            HashSet<string>? _words;
            bool? _open;

            public Names(SemanticWorkspace.Snapshot snapshot, ProjectInfo project)
            {
                _snapshot = snapshot;
                _project = project;
            }

            CancellationToken Token => _snapshot.CancellationToken;

            List<CSharpCompilation> Compilations
            {
                get
                {
                    if (_compilations is not null) return _compilations;
                    _used = new List<ProjectInfo> { _project };
                    for (int i = 0; i < _used.Count; i++)
                    {
                        foreach (var path in _used[i].ProjectReferences)
                        {
                            if (_snapshot.Find(path) is { } p && !_used.Contains(p)) _used.Add(p);
                        }
                    }

                    return _compilations = _used.Select(_snapshot.Compile).ToList();
                }
            }

            /// <summary>Whether data can have names that no declaration shows: tables, dynamic objects, packages that are not there.</summary>
            bool IsOpen => _open ??= IsIncomplete || _snapshot.Projects.Any(p => _snapshot.Mentions(p, NamedAtRunTime));

            bool IsIncomplete => _used.Any(p => p.Problems.Count > 0 || p.ProjectReferences.Any(r => _snapshot.Find(r) is null));

            /// <summary>A binding to an object whose class is known.</summary>
            public Problem? OfClass(string className, string path, int line)
            {
                var parts = path.Trim().Split('.').Select(p => Segment.Match(p.Trim())).ToList();
                if (parts.Any(p => !p.Success) || Compilations[0].GetTypeByMetadataName(className) is not { } type || !IsClosed(type) || _project.Problems.Count > 0) return null;
                var name = parts[0].Groups["name"].Value;
                var properties = Members(type, name).OfType<IPropertySymbol>().Where(IsBindable).ToList();
                if (properties.Count > 0) return FindNext(path.Trim(), parts, properties) is { } next ? next with { Line = line } : null;
                if (Members(type, name + "Property").Any() || IsGenerated(name, type)) return null;
                var close = Members(type, null).OfType<IPropertySymbol>().Where(p => IsBindable(p) && p.DeclaringSyntaxReferences.Length > 0).Select(p => p.Name);
                return new Problem("binding " + name, line, $"{{Binding {path.Trim()}, ElementName=...}}: {type.Name}, the class of that element, has no public property {name}, so this shows nothing.{Similar(name, close)}");
            }

            public Problem? Problem(string path, int line)
            {
                path = path.Trim();
                if (path.Length == 0 || path == "." || path.IndexOf('(') >= 0 || path.IndexOf('/') >= 0) return null;
                if (!_paths.TryGetValue(path, out var problem)) _paths[path] = problem = Find(path);
                return problem is null ? null : problem with { Line = line };
            }

            Problem? Find(string path)
            {
                var parts = path.Split('.').Select(p => Segment.Match(p.Trim())).ToList();
                if (parts.Any(p => !p.Success)) return null;
                var name = parts[0].Groups["name"].Value;
                var members = Compilations.SelectMany(c => c.GetSymbolsWithName(name, SymbolFilter.Member, Token)).ToList();
                var properties = members.OfType<IPropertySymbol>().Where(IsBindable).ToList();
                if (properties.Count > 0) return FindNext(path, parts, properties);
                if (Usual.Contains(name) || IsGenerated(name, null)) return null;
                string binding = "{Binding " + path + "}", key = "binding " + name;
                var other = members.FirstOrDefault(m => m is IFieldSymbol or IPropertySymbol && m.ContainingType.TypeKind != TypeKind.Enum);
                if (IsOpen || IsOutside(name)) return null;
                if (other is not null)
                {
                    var what = other is IFieldSymbol ? "a field" : other.IsStatic ? "a static property" : "a property that is not public";
                    return new Problem(key, 0, $"{binding}: {name} of {other.ContainingType.Name} is {what}. WPF binds to public properties only, so this shows nothing.");
                }

                if (InText(name)) return null;
                var close = Compilations.SelectMany(c => c.GetSymbolsWithName(_ => true, SymbolFilter.Member, Token)).OfType<IPropertySymbol>().Where(IsBindable).Select(p => p.Name);
                return new Problem(key, 0, $"{binding}: no class has a public property {name}, so this shows nothing and gives no error. Add it to the class of the DataContext, if you have not yet, or correct the name.{Similar(name, close)}");
            }

            /// <summary>The names after the first one: "Selected.Quantity".</summary>
            Problem? FindNext(string path, List<Match> parts, List<IPropertySymbol> properties)
            {
                for (int i = 1; i < parts.Count; i++)
                {
                    if (parts[i - 1].Groups["index"].Success) return null; // what an indexer gives
                    var types = properties.Select(p => p.Type is INamedTypeSymbol { OriginalDefinition: { SpecialType: SpecialType.System_Nullable_T } } n ? n.TypeArguments[0] : p.Type)
                        .Distinct(SymbolEqualityComparer.Default).OfType<ITypeSymbol>().ToList();
                    var name = parts[i].Groups["name"].Value;
                    if (types.Any(t => !IsClosed(t)) || name is "Value" or "HasValue") return null; // of a Nullable, perhaps
                    var next = types.SelectMany(t => Members(t, name)).OfType<IPropertySymbol>().Where(IsBindable).ToList();
                    if (next.Count > 0)
                    {
                        properties = next;
                        continue;
                    }

                    if (types.Any(t => IsGenerated(name, t)) || IsOpen) return null;
                    var type = types[0];
                    var close = types.SelectMany(t => Members(t, null)).OfType<IPropertySymbol>().Where(IsBindable).Select(p => p.Name);
                    return new Problem("binding " + path, 0, $"{{Binding {path}}}: {parts[i - 1].Groups["name"].Value} is of type {type.Name}, which has no public property {name}, so this shows nothing.{Similar(name, close)}");
                }

                return null;
            }

            static bool IsBindable(IPropertySymbol p) => p is { IsStatic: false, IsIndexer: false } && (p.DeclaredAccessibility == Accessibility.Public || p.ContainingType.TypeKind == TypeKind.Interface);

            /// <summary>A type whose properties are all known: a class or struct down to its last base type, or an interface that anything can stand behind is not.</summary>
            static bool IsClosed(ITypeSymbol type)
            {
                if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.SpecialType == SpecialType.System_Object) return false;

                // Of a class that others derive from, the object can be one of those.
                if (type is { IsAbstract: true }) return false;
                for (var t = type; t is not null; t = t.BaseType) if (t.TypeKind == TypeKind.Error) return false;
                return true;
            }

            static IEnumerable<ISymbol> Members(ITypeSymbol type, string? name)
            {
                for (ITypeSymbol? t = type; t is not null; t = t.BaseType)
                {
                    foreach (var member in name is null ? t.GetMembers() : t.GetMembers(name)) yield return member;
                }
            }

            /// <summary>[ObservableProperty] string _name; makes Name, and [RelayCommand] void Save() makes SaveCommand: a generator writes them at build time.</summary>
            bool IsGenerated(string name, ITypeSymbol? of)
            {
                var small = char.ToLowerInvariant(name[0]) + name.Substring(1);
                var from = new List<string> { "_" + small, small, "m_" + small };
                const string Command = "Command";
                if (name.Length > Command.Length && name.EndsWith(Command, StringComparison.Ordinal))
                {
                    var method = name.Substring(0, name.Length - Command.Length);
                    from.AddRange(new[] { method, method + "Async", "On" + method });
                }

                var members = of is null ? from.SelectMany(n => Compilations.SelectMany(c => c.GetSymbolsWithName(n, SymbolFilter.Member, Token))) : from.SelectMany(n => Members(of, n));
                return members.Where(m => m is IFieldSymbol or IMethodSymbol).SelectMany(m => m.DeclaringSyntaxReferences).Any(r => r.GetSyntax(Token).AncestorsAndSelf().OfType<MemberDeclarationSyntax>().First().AttributeLists.Count > 0);
            }

            /// <summary>A project that this one does not use has the name, or a type of a library that the code speaks of has it.</summary>
            bool IsOutside(string name)
            {
                if (_snapshot.Projects.Any(p => !_used.Contains(p) && _snapshot.Mentions(p, new[] { name }))) return true;
                _words ??= new HashSet<string>(Compilations.SelectMany(c => c.SyntaxTrees).SelectMany(t => t.GetRoot(Token).DescendantTokens()).Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText), StringComparer.Ordinal);
                return Has(Compilations[0].GlobalNamespace);

                bool Has(INamespaceSymbol space)
                {
                    Token.ThrowIfCancellationRequested();
                    foreach (var type in space.GetTypeMembers())
                    {
                        if (type.DeclaredAccessibility == Accessibility.Public && type.DeclaringSyntaxReferences.Length == 0 && _words.Contains(type.Name) && Members(type, name).OfType<IPropertySymbol>().Any(IsBindable)) return true;
                    }

                    return space.GetNamespaceMembers().Any(Has);
                }
            }

            /// <summary>A string of the code has the name: a key, a column, something that is looked up by it.</summary>
            bool InText(string name) => Compilations.SelectMany(c => c.SyntaxTrees).SelectMany(t => t.GetRoot(Token).DescendantTokens())
                .Any(t => t.IsKind(SyntaxKind.StringLiteralToken) && t.ValueText.IndexOf(name, StringComparison.Ordinal) >= 0);
        }

        /// <summary>
        /// Where the resources of the repository are. What counts was tried with .NET Framework 4.8: a StaticResource is looked up while the
        /// file is read, so what comes later in the file is not there yet, except inside one dictionary, whose entries are made when they are used.
        /// </summary>
        sealed class Resources
        {
            readonly SemanticWorkspace.Snapshot _snapshot;
            readonly string _root;
            readonly string _file;
            List<(string Path, XDocument Document)>? _others;
            bool? _open;

            public Resources(SemanticWorkspace.Snapshot snapshot, string root, string file)
            {
                _snapshot = snapshot;
                _root = root;
                _file = file;
            }

            List<(string Path, XDocument Document)> Others
            {
                get
                {
                    if (_others is not null) return _others;
                    _others = new List<(string, XDocument)>();
                    foreach (var path in _snapshot.Files.Where(IsXaml).Where(f => !PathUtil.Comparer.Equals(f, _file)).Take(MaxFiles))
                    {
                        _snapshot.CancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            if (Parse(TextFile.Read(path).Text) is { Root: { } } document) _others.Add((path, document));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _open = true;
                        }
                    }

                    return _others;
                }
            }

            public Problem? Problem(XDocument document, XElement element, XAttribute attribute, string kind, string key, int line)
            {
                if (key.Length == 0) return null;
                var own = Definitions(document, key).ToList();
                bool isStatic = kind == "StaticResource";
                XElement? late = null, elsewhere = null;
                foreach (var definition in own)
                {
                    var dictionary = definition.Ancestors().FirstOrDefault(IsResources);
                    var owner = dictionary?.Parent ?? document.Root!;
                    if (!element.AncestorsAndSelf().Contains(owner)) elsewhere = definition;
                    else if (!isStatic || element.AncestorsAndSelf().Contains(dictionary ?? document.Root!) || IsBefore(definition, attribute)) return null;
                    else late = definition;
                }

                if (Others.Any(o => o.Document.Root!.Name.LocalName == "Application" && Definitions(o.Document, key).Any())) return null;
                var dictionaries = Others.Where(o => o.Document.Root!.Name.LocalName == "ResourceDictionary" && Definitions(o.Document, key).Any()).ToList();
                if (dictionaries.Any(d => IsMerged(d.Path, document)) || IsOpen(document) || InCode(key)) return null;
                if (dictionaries.Count > 0 && _snapshot.Projects.Any(p => _snapshot.Mentions(p, new[] { "MergedDictionaries" }))) return null; // the code may merge it, by a name it puts together

                string use = $"{{{kind} {key}}}", fails = isStatic ? "so the program fails when this is loaded" : "so it has no effect";
                string? why = null;
                if (late is not null) why = $"{key} is defined after this, at line {LineOf(late)}, and a StaticResource finds only what comes before it, {fails}. Move the resource up, to the Resources of an element around this one or to App.xaml.";
                else if (dictionaries.Count > 0) why = $"{key} is defined in {Display(dictionaries[0].Path)}, which no file merges, {fails}. Add <ResourceDictionary Source=\"...\" /> for it to the MergedDictionaries of App.xaml, before the dictionaries that use it.";
                else if (elsewhere is not null) why = $"{key} is defined at line {LineOf(elsewhere)}, in the Resources of an element that is not around this one, {fails}. Move it to the Resources of the root element or to App.xaml.";
                else if (Others.FirstOrDefault(o => Definitions(o.Document, key).Any()) is { Document: { } } window)
                {
                    if (!isStatic) return null; // this can be a part of that window
                    why = $"{key} is a resource of {Display(window.Path)} only, which this file does not see, {fails}. Move it to App.xaml.";
                }
                else if (IsConverter(key) is { } type) why = $"{key} is a class, not a resource, {fails}. Give it an entry in the Resources of the root element first: <{type} x:Key=\"{key}\" />.";
                else why = $"no file defines a resource with this key, {fails}.{Similar(key, Others.Select(o => o.Document).Append(document).SelectMany(Keys))}";
                return new Problem(kind + " " + key, line, use + ": " + why);
            }

            /// <summary>
            /// Dictionaries that are merged in the wrong order. Tried with .NET Framework 4.8: a StaticResource in one of them finds what is in the ones before it, and not what
            /// is in the ones after it. Loading them works, the setter of the style has no value, and the first window with that style fails in its layout.
            /// </summary>
            public IEnumerable<Problem> Order(XDocument document)
            {
                foreach (var list in document.Root!.DescendantsAndSelf().Where(e => e.Name.LocalName.EndsWith(".MergedDictionaries", StringComparison.Ordinal)))
                {
                    var merged = list.Elements().Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute("Source") is not null).Select(e => (Element: e, File: OfSource(e.Attribute("Source")!.Value))).ToList();
                    for (int i = 0; i < merged.Count - 1; i++)
                    {
                        if (merged[i].File is not { } file) continue;
                        foreach (var key in StaticKeys(file.Document).Distinct())
                        {
                            var definers = Others.Select(o => o.Document).Append(document).Where(d => Definitions(d, key).Any()).ToList();
                            if (definers.Count == 0 || !definers.All(d => merged.FindIndex(m => m.File?.Document == d) > i) || IsOpen(document) || InCode(key)) continue;
                            var later = merged.Skip(i + 1).First(m => m.File?.Document == definers[0]);
                            string first = Path.GetFileName(later.File!.Value.Path), user = Path.GetFileName(file.Path);
                            yield return new Problem($"order {user} {first}", LineOf(merged[i].Element),
                                $"{user} uses {{StaticResource {key}}}, which is in {first}. A StaticResource finds only what is merged before it: here it has no value, and a window that uses it fails. Put the line of {first} (line {LineOf(later.Element)}) before the line of {user}.");
                            break;
                        }
                    }
                }
            }

            /// <summary>The only file of the repository with the name of a Source.</summary>
            (string Path, XDocument Document)? OfSource(string source)
            {
                var files = Others.Where(o => Path.GetFileName(o.Path).Equals(FileName(source), StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                return files.Count == 1 ? files[0] : null;
            }

            static IEnumerable<string> StaticKeys(XDocument document)
            {
                foreach (var value in document.Root!.DescendantsAndSelf().Attributes().Select(a => a.Value).Where(v => v.StartsWith("{", StringComparison.Ordinal) && !v.StartsWith("{}", StringComparison.Ordinal)))
                {
                    var all = new List<Markup>();
                    Read(value, 0, all);
                    foreach (var markup in all.Where(m => m.Name == "StaticResource"))
                    {
                        if ((markup.Get("ResourceKey") ?? markup.First) is { Length: > 0 } key) yield return key;
                    }
                }
            }

            string Display(string path) => PathUtil.IsUnder(_root, path) ? path.Substring(PathUtil.Normalize(_root).Length).TrimStart('\\', '/').Replace('\\', '/') : path;

            static bool IsResources(XElement e) => e.Name.LocalName.EndsWith(".Resources", StringComparison.Ordinal);

            static bool IsBefore(XElement definition, XAttribute use)
            {
                IXmlLineInfo a = definition, b = use;
                return a.LineNumber < b.LineNumber || a.LineNumber == b.LineNumber && a.LinePosition < b.LinePosition;
            }

            static IEnumerable<string> Keys(XDocument document) =>
                document.Root!.Descendants().Select(e => e.Attribute(XName.Get("Key", X))?.Value).Where(k => k is not null && !k.StartsWith("{", StringComparison.Ordinal))!;

            static IEnumerable<XElement> Definitions(XDocument document, string key) => document.Root!.Descendants().Where(e => e.Attribute(XName.Get("Key", X))?.Value == key);

            static IEnumerable<string> Sources(XDocument document) => document.Root!.DescendantsAndSelf().Where(e => e.Name.LocalName == "ResourceDictionary").Select(e => e.Attribute("Source")?.Value).Where(s => s is not null)!;

            static string FileName(string source) => source.Substring(source.LastIndexOfAny(new[] { '/', '\\' }) + 1);

            /// <summary>Some file merges the dictionary, or WPF does so itself; which windows then see it is not looked at.</summary>
            bool IsMerged(string path, XDocument document)
            {
                var name = Path.GetFileName(path);
                return name.Equals("Generic.xaml", StringComparison.OrdinalIgnoreCase)
                    || Others.Select(o => o.Document).Append(document).SelectMany(Sources).Any(s => FileName(s).Equals(name, StringComparison.OrdinalIgnoreCase))
                    || _snapshot.Projects.Any(p => _snapshot.Mentions(p, new[] { name }));
            }

            /// <summary>Resources can come from outside the repository: a library's dictionaries, a program that uses these controls.</summary>
            bool IsOpen(XDocument document)
            {
                if (_open is { } known) return known;
                var all = Others.Select(o => o.Document).Append(document).ToList();
                var files = new HashSet<string>(Others.Select(o => Path.GetFileName(o.Path)).Append(Path.GetFileName(_file)), StringComparer.OrdinalIgnoreCase);
                bool open = !all.Any(d => d.Root!.Name.LocalName == "Application")
                    || all.SelectMany(Sources).Any(s => !files.Contains(FileName(s)))
                    || all.SelectMany(d => d.Root!.Descendants()).Any(e => e.Name.LocalName.EndsWith(".MergedDictionaries", StringComparison.Ordinal) && e.Elements().Any(c => c.Name.LocalName != "ResourceDictionary"))
                    // Code that changes the theme takes one dictionary of the repository for another, whose keys are known. One that it fills itself is not.
                    || _snapshot.Projects.Any(p => _snapshot.Mentions(p, new[] { "MergedDictionaries" }))
                    && _snapshot.Projects.Any(p => _snapshot.Mentions(p, new[] { "ResourceDictionary()", "XamlReader" }) || _snapshot.AnyFile(p, NamesLibrary));
                _open = open;
                return open;
            }

            /// <summary>"/Name;component/" of an assembly that is not one of the repository, or that is put together.</summary>
            bool NamesLibrary(string code)
            {
                const string Component = ";component/";
                for (int i = code.IndexOf(Component, StringComparison.OrdinalIgnoreCase); i >= 0; i = code.IndexOf(Component, i + 1, StringComparison.OrdinalIgnoreCase))
                {
                    int start = i;
                    while (start > 0 && (char.IsLetterOrDigit(code[start - 1]) || code[start - 1] is '.' or '_' or '-')) start--;
                    if (_snapshot.ProjectForAssembly(code.Substring(start, i - start)) is null) return true;
                }

                return false;
            }

            bool InCode(string key) => _snapshot.Projects.Any(p => _snapshot.Mentions(p, new[] { "\"" + key + "\"" }));

            /// <summary>The element to declare a class with that is used as if it were a resource, or null when there is no such class.</summary>
            string? IsConverter(string key)
            {
                if (key is "BooleanToVisibilityConverter" or "AlternationConverter" or "BorderGapMaskConverter") return key;
                return Regex.IsMatch(key, @"^[\p{L}_]\w*$", RegexOptions.CultureInvariant) &&
                    _snapshot.Projects.Any(p => _snapshot.Mentions(p, new[] { $"class {key} ", $"class {key}:", $"class {key}\n", $"class {key}\r" })) ? "local:" + key : null;
            }
        }
    }
}
