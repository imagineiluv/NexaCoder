using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The calls in a file, with the type each is made on as far as the file itself says it (a field, a parameter, a local), the
    /// methods it hands on as handlers or finds by their names, the bases of its types, and the setting keys it uses. By syntax alone:
    /// it works as soon as the file is parsed, and also where packages are missing and nothing compiles.
    /// </summary>
    internal sealed class CodeCalls
    {
        public static readonly CodeCalls None = new();

        // Calls that nearly every file makes on library types: where the type is not known they are left out, or they would only fill the index.
        internal static readonly HashSet<string> Usual = new(StringComparer.Ordinal)
        {
            "ToString", "Equals", "GetHashCode", "GetType", "Select", "Where", "ToList", "ToArray", "Any", "All", "First", "FirstOrDefault", "Single", "SingleOrDefault",
            "OrderBy", "OrderByDescending", "ThenBy", "Sum", "Count", "Max", "Min", "Contains", "ContainsKey", "TryGetValue", "AddRange", "Append", "AppendLine", "Format",
            "Trim", "Split", "Join", "Replace", "Substring", "StartsWith", "EndsWith", "IndexOf", "ToLowerInvariant", "ToUpperInvariant", "ToLower", "ToUpper", "IsNullOrEmpty",
            "IsNullOrWhiteSpace", "ConfigureAwait", "GroupBy", "Distinct", "Concat", "Skip", "Take", "SelectMany", "ToDictionary", "Cast", "OfType", "nameof",
        };

        // "credit.overdueDays", "Orders:MaxLines", and "credit.limit." that a value is added to; not a sentence, a file or a format.
        static readonly Regex Key = new(@"^[A-Za-z][A-Za-z0-9]*(?:[.:][A-Za-z][A-Za-z0-9]*)+[.:]?$|^[A-Za-z][A-Za-z0-9]*[.:]$", RegexOptions.CultureInvariant);

        // Methods that take the name of the method to call: GetMethod, InvokeMember, CreateDelegate, and the helpers a program has for it.
        static readonly Regex ByName = new(@"^(?:GetMethod|GetRuntimeMethod|GetDeclaredMethod|InvokeMember|CreateDelegate|GetMember)$|(?:Invoke|Call|Execute|Dispatch|Run)\w*(?:Method|Function|Action|Command|ByName|Async)?$|Method", RegexOptions.CultureInvariant);
        static readonly Regex Identifier = new(@"^[A-Za-z_]\w{2,}$", RegexOptions.CultureInvariant);
        static readonly HashSet<string> AttributeReads = new(StringComparer.Ordinal) { "GetCustomAttribute", "GetCustomAttributes", "IsDefined" };
        static readonly HashSet<string> Reflection = new(StringComparer.Ordinal) { "GetMethod", "GetRuntimeMethod", "GetDeclaredMethod", "InvokeMember", "CreateDelegate", "GetMember" };
        static readonly Regex Registers = new(@"^(?:Try)?(?:Add|Register|Bind|Map|For|Use)", RegexOptions.CultureInvariant);
        static readonly Regex Resolves = new(@"^(?:Get|Resolve|Create)\w*$", RegexOptions.CultureInvariant); // GetRequiredService<IStock>()

        static readonly HashSet<string> OneOf = new(StringComparer.Ordinal)
        {
            "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault", "ElementAt", "Find", "GetValueOrDefault", "Dequeue", "Peek", "Pop", "Take", "Max", "Min",
        };

        static readonly HashSet<string> SameElements = new(StringComparer.Ordinal)
        {
            "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "ToList", "ToArray", "Reverse", "Concat", "Distinct", "Skip", "Take", "AsEnumerable", "GetConsumingEnumerable", "FindAll", "AsReadOnly",
        };

        const int MaxTexts = 8; // a variable can have

        readonly List<Call> _calls = new();
        readonly List<Lookup> _lookups = new();
        readonly List<(string Attribute, string Type, string Name)> _marked = new();
        readonly List<(string Attribute, int Line)> _scans = new();
        readonly List<Handler> _handlers = new();
        readonly List<(string Event, string Type, int Line)> _raises = new();
        readonly List<(string Event, string From, string? Owner, int Line)> _relays = new();
        readonly List<(string Type, string With, int Line)> _sends = new();
        readonly List<(string Service, string Class, int Line)> _registered = new();
        readonly List<(string Name, string Type, string Value, int Line)> _states = new();
        readonly List<(string Type, string Base)> _bases = new();
        readonly List<(string Key, int Line)> _keys = new();
        readonly List<(string Type, string Name, string Of)> _fields = new();
        readonly List<(string Type, string Name, string Value)> _texts = new();
        readonly List<Given> _given = new();

        /// <summary>
        /// Begins a type that this file alone does not say: "?Shop.Stock" is what the member Stock of Shop is, which another part of the
        /// partial class or a base class declares; without one, the static class Stock.
        /// </summary>
        public const char Elsewhere = '?';

        /// <summary>Begins the name of a method that is called on base.</summary>
        public const string OfBase = "base.";

        /// <param name="Type">
        /// The type the call is made on, by its simple name; null when the file does not say it. "Selector.For" is the type of what For
        /// of Selector gives: only the index knows it.
        /// </param>
        /// <param name="Own">Made without a receiver, on this or on base: a member of the type itself or of its bases.</param>
        /// <param name="Name">The method, or ".ctor" for an object that is made.</param>
        public sealed record Call(string? Type, bool Own, string Name, int Line);

        /// <param name="Event">The type argument of the method it is handed to (Subscribe&lt;OrderPlaced&gt;), or the event or delegate it is given to.</param>
        /// <param name="Owner">The type that has the event, when the file says it.</param>
        /// <param name="To">What it is handed to: Subscribe, Thread, Task.Run; null for an event.</param>
        public sealed record Handler(string? Type, bool Own, string Name, string? Event, string? Owner, string? To, int Line);

        /// <param name="Type">The type it is looked for in, null when the file does not say it.</param>
        /// <param name="Start">The name, or how it begins when it is put together ("On" + name).</param>
        /// <param name="End">How a name that is put together ends.</param>
        /// <param name="With">The method that is given the name: GetMethod, InvokeMember, a helper.</param>
        public sealed record Lookup(string? Type, string Start, string End, bool Whole, string With, int Line)
        {
            /// <summary>
            /// The parts of a name that is put together with parameters of the method around it, which its callers know:
            /// kind + "_" + name is "#0", "_", "#1". Null when no parameter is in it.
            /// </summary>
            public IReadOnlyList<string>? Parts { get; init; }
        }

        /// <summary>
        /// The arguments of a call that are a text or name one: "=LOAD" for "LOAD", "Tags.LOAD" for a constant, "?Shop.kind" for a field
        /// of the type around it, null for anything else.
        /// </summary>
        public sealed record Given(string Name, IReadOnlyList<string?> Arguments, int Line);

        public IReadOnlyList<Call> Calls => _calls;

        /// <summary>Methods that are found by their names and then called: type.GetMethod("OnStart"), Dispatch("OnStart").</summary>
        public IReadOnlyList<Lookup> Lookups => _lookups;

        /// <summary>The methods with attributes, by the attribute's name without "Attribute".</summary>
        public IReadOnlyList<(string Attribute, string Type, string Name)> Marked => _marked;

        /// <summary>Where code looks for an attribute, as it does to find the methods that have it.</summary>
        public IReadOnlyList<(string Attribute, int Line)> Scans => _scans;

        /// <summary>Methods that are handed on and not called: bus.Subscribe&lt;T&gt;(x.OnT), button.Click += OnClick.</summary>
        public IReadOnlyList<Handler> Handlers => _handlers;

        /// <summary>Where a type calls its own event or delegate: Changed?.Invoke(this, e), _done(result).</summary>
        public IReadOnlyList<(string Event, string Type, int Line)> Raises => _raises;

        /// <summary>Events that are raised because another one was: _port.Changed += (s, e) => { Changed?.Invoke(s, e); }.</summary>
        public IReadOnlyList<(string Event, string From, string? Owner, int Line)> Relays => _relays;

        /// <summary>Objects that are made only to hand them on, and what they are handed to: bus.Publish(new OrderPlaced(id)).</summary>
        public IReadOnlyList<(string Type, string With, int Line)> Sends => _sends;

        /// <summary>Which class stands for an interface: AddTransient&lt;IStock, MemoryStock&gt;(), Register(typeof(IStock), typeof(MemoryStock)).</summary>
        public IReadOnlyList<(string Service, string Class, int Line)> Registered => _registered;

        /// <summary>Named values that are given to something, as the states of a state machine are: Status = OrderStatus.Paid.</summary>
        public IReadOnlyList<(string Name, string Type, string Value, int Line)> States => _states;

        /// <summary>The classes and interfaces the types of the file name after the colon.</summary>
        public IReadOnlyList<(string Type, string Base)> Bases => _bases;

        /// <summary>The fields and properties of the types, with the type each has; "" for one that is none of the repository (string, int[]).</summary>
        public IReadOnlyList<(string Type, string Name, string Of)> Fields => _fields;

        /// <summary>Constants and fields that are given a text where they are declared: const string Load = "LOAD".</summary>
        public IReadOnlyList<(string Type, string Name, string Value)> Texts => _texts;

        /// <summary>Calls with a name in their arguments, for methods that look up what they are given.</summary>
        public IReadOnlyList<Given> GivenNames => _given;

        /// <summary>Texts that look like the key of a setting.</summary>
        public IReadOnlyList<(string Key, int Line)> Keys => _keys;

        public static CodeCalls Collect(SyntaxNode root)
        {
            var found = new CodeCalls();
            foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()) found.AddType(type);
            foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.StringLiteralExpression)))
            {
                var text = literal.Token.ValueText;
                if (text.Length is > 3 and < 100 && Key.IsMatch(text)) found._keys.Add((text, Line(literal)));
            }

            return found._calls.Count + found._handlers.Count + found._bases.Count + found._keys.Count + found._marked.Count + found._fields.Count == 0 ? None : found;
        }

        void AddType(BaseTypeDeclarationSyntax type)
        {
            var name = type.Identifier.ValueText;
            if (type.BaseList is { } list) _bases.AddRange(list.Types.Select(t => NameOf(t.Type)).Where(n => n is not null).Select(n => (name, n!)));
            if (type is not TypeDeclarationSyntax { Members: var members } declared) return;

            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            var elements = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var parameter in declared.ChildNodes().OfType<ParameterListSyntax>().SelectMany(p => p.Parameters)) Know(parameter.Identifier, parameter.Type);
            foreach (var member in members)
            {
                if (member is PropertyDeclarationSyntax property) Know(property.Identifier, property.Type);
                else if (member is BaseFieldDeclarationSyntax field)
                {
                    foreach (var variable in field.Declaration.Variables)
                    {
                        Know(variable.Identifier, field.Declaration.Type);
                        if (variable.Initializer?.Value is LiteralExpressionSyntax text && text.IsKind(SyntaxKind.StringLiteralExpression) && Identifier.IsMatch(text.Token.ValueText))
                            _texts.Add((name, variable.Identifier.ValueText, text.Token.ValueText));
                    }
                }
            }

            void Know(SyntaxToken identifier, TypeSyntax? of)
            {
                if (of is null) return;
                _fields.Add((name, identifier.ValueText, NameOf(of) ?? ""));
                if (NameOf(of) is { } plain) known[identifier.ValueText] = plain;
                if (ElementOf(of) is { } element) elements[identifier.ValueText] = element;
            }

            foreach (var member in members.Where(m => m is not BaseTypeDeclarationSyntax)) new Reader(this, name, declared, known, elements, member).Read();
            foreach (var method in members.OfType<MethodDeclarationSyntax>())
            {
                _marked.AddRange(method.AttributeLists.SelectMany(l => l.Attributes).Select(a => NameOf(a.Name)).Where(a => a is not null).Select(a => (Plain(a!), name, method.Identifier.ValueText)));
            }
        }

        static string Plain(string attribute) => attribute.Length > 9 && attribute.EndsWith("Attribute", StringComparison.Ordinal) ? attribute.Substring(0, attribute.Length - 9) : attribute;

        /// <summary>What a collection holds: IHandler[], List&lt;IHandler&gt;, Dictionary&lt;string, IHandler&gt;, Lazy&lt;IHandler&gt;.</summary>
        static string? ElementOf(TypeSyntax type) => type switch
        {
            ArrayTypeSyntax a => NameOf(a.ElementType),
            NullableTypeSyntax n => ElementOf(n.ElementType),
            QualifiedNameSyntax q => ElementOf(q.Right),
            GenericNameSyntax { TypeArgumentList: { Arguments: { Count: 1 or 2 } held } } => NameOf(held[held.Count - 1]),
            _ => null,
        };

        /// <summary>The type of a value that names it: new T(), (T)x, x as T.</summary>
        static string? Made(ExpressionSyntax? value) => value switch
        {
            ObjectCreationExpressionSyntax o => NameOf(o.Type),
            CastExpressionSyntax c => NameOf(c.Type),
            BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AsExpression) && b.Right is TypeSyntax t => NameOf(t),
            ParenthesizedExpressionSyntax p => Made(p.Expression),
            _ => null,
        };

        internal static string? NameOf(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax q => NameOf(q.Right),
            AliasQualifiedNameSyntax a => NameOf(a.Name),
            SimpleNameSyntax s => s.Identifier.ValueText,
            NullableTypeSyntax n => NameOf(n.ElementType),
            _ => null, // string, arrays, tuples: nothing in the repository
        };

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        /// <summary>One member of a type, with the names that are known in it.</summary>
        sealed class Reader
        {
            readonly CodeCalls _found;
            readonly string _type;
            readonly TypeDeclarationSyntax _declared;
            readonly Dictionary<string, string> _members;
            readonly Dictionary<string, string> _elements;
            readonly Dictionary<string, string> _locals = new(StringComparer.Ordinal);
            readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
            readonly Dictionary<string, ExpressionSyntax> _values = new(StringComparer.Ordinal); // of the locals, to see which type a Type is of
            readonly HashSet<string> _functions = new(StringComparer.Ordinal);
            readonly MemberDeclarationSyntax _member;

            public Reader(CodeCalls found, string type, TypeDeclarationSyntax declared, Dictionary<string, string> members, Dictionary<string, string> elements, MemberDeclarationSyntax member)
            {
                _elements = new Dictionary<string, string>(elements, StringComparer.Ordinal);
                _found = found;
                _type = type;
                _declared = declared;
                _members = members;
                _member = member;
            }

            public void Read()
            {
                foreach (var node in _member.DescendantNodes()) Declare(node);
                foreach (var node in _member.DescendantNodes())
                {
                    switch (node)
                    {
                        case InvocationExpressionSyntax call:
                            AddCall(call);
                            break;
                        case ObjectCreationExpressionSyntax made when NameOf(made.Type) is { } type:
                            _found._calls.Add(new Call(type, false, ".ctor", Line(made)));
                            break;
                        case ArgumentSyntax { Expression: ObjectCreationExpressionSyntax sent, Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax sender } }:
                            if (NameOf(sent.Type) is { } message && Called(sender) is { } how) _found._sends.Add((message, how, Line(sent)));
                            break;
                        case ArgumentSyntax { Expression: MemberAccessExpressionSyntax or IdentifierNameSyntax, Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax taker } } argument:
                            AddHandler(argument.Expression, TypeArgument(taker), null, Called(taker));
                            break;
                        // Not "x.Changed += new EventHandler(OnChanged)": below.
                        case ArgumentSyntax { Expression: MemberAccessExpressionSyntax or IdentifierNameSyntax, Parent: ArgumentListSyntax { Parent: ObjectCreationExpressionSyntax { Parent: not AssignmentExpressionSyntax } holder } } argument:
                            AddHandler(argument.Expression, null, null, NameOf(holder.Type));
                            break;
                        case AssignmentExpressionSyntax given when given.IsKind(SyntaxKind.AddAssignmentExpression) || given.IsKind(SyntaxKind.SimpleAssignmentExpression):
                            AddHandler(given.Right is ObjectCreationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } one } } ? one[0].Expression : given.Right,
                                given.Left is MemberAccessExpressionSyntax m ? m.Name.Identifier.ValueText : given.Left.ToString(), given.Left is MemberAccessExpressionSyntax { Expression: var owner } ? owner is ThisExpressionSyntax ? _type : TypeOf(owner) : _type, null);
                            AddState(given.Left, given.Right);
                            if (given.Right is AnonymousFunctionExpressionSyntax inline && given.IsKind(SyntaxKind.AddAssignmentExpression)) AddInline(inline, given.Left);
                            break;
                    }
                }
            }

            void Declare(SyntaxNode node)
            {
                switch (node)
                {
                    case ParameterSyntax p:
                        Local(p.Identifier, p.Type is not null ? NameOf(p.Type) : GivenTo(p));
                        Holds(p.Identifier, p.Type is null ? null : ElementOf(p.Type));
                        break;
                    case VariableDeclarationSyntax { Parent: not BaseFieldDeclarationSyntax } v:
                        foreach (var variable in v.Variables)
                        {
                            Local(variable.Identifier, v.Type.IsVar ? variable.Initializer is null ? null : TypeOf(variable.Initializer.Value) : NameOf(v.Type));
                            Holds(variable.Identifier, v.Type.IsVar ? variable.Initializer is null ? null : Element(variable.Initializer.Value) : ElementOf(v.Type));
                            if (variable.Initializer?.Value is { } value) _values[variable.Identifier.ValueText] = value;
                        }

                        break;
                    case ForEachStatementSyntax f:
                        Local(f.Identifier, f.Type.IsVar ? Element(f.Expression) : NameOf(f.Type));
                        break;
                    case DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax d } pattern:
                        Local(d.Identifier, NameOf(pattern.Type));
                        break;
                    case DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax d } declaration:
                        // _handlers.TryGetValue(key, out var handler)
                        Local(d.Identifier, !declaration.Type.IsVar ? NameOf(declaration.Type)
                            : declaration.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "TryGetValue" or "TryDequeue" or "TryTake" or "TryPop" or "TryPeek" } } } from } } }
                            ? Element(from.Expression) : null);
                        break;
                    case LocalFunctionStatementSyntax function:
                        _functions.Add(function.Identifier.ValueText);
                        break;
                }
            }

            /// <summary>A name used twice for different types in one member is not known.</summary>
            void Local(SyntaxToken name, string? type)
            {
                var text = name.ValueText;
                if (type is null || type == "var" || (_locals.TryGetValue(text, out var before) && before != type)) _hidden.Add(text);
                else _locals[text] = type;
            }

            /// <summary>Two type arguments, or two typeof, in a call that registers or binds.</summary>
            void AddRegistered(InvocationExpressionSyntax call)
            {
                var name = call.Expression is MemberAccessExpressionSyntax access ? access.Name : call.Expression as SimpleNameSyntax;
                if (name is null || !Registers.IsMatch(name.Identifier.ValueText)) return;
                var types = name is GenericNameSyntax { TypeArgumentList: { Arguments: var given } } ? given.ToList()
                    : call.ArgumentList.Arguments.Select(a => a.Expression).OfType<TypeOfExpressionSyntax>().Select(t => t.Type).ToList();
                if (types.Count == 2 && NameOf(types[0]) is { } service && NameOf(types[1]) is { } type) _found._registered.Add((service, type, Line(call)));
            }

            /// <summary>A name in the arguments of a method that looks a method up, and the attributes code asks for.</summary>
            void AddLookup(InvocationExpressionSyntax call)
            {
                var simple = call.Expression switch
                {
                    MemberAccessExpressionSyntax a => a.Name,
                    MemberBindingExpressionSyntax b => b.Name,
                    SimpleNameSyntax s => s,
                    _ => null,
                };
                if (simple is null) return;
                var with = simple.Identifier.ValueText;
                if (AttributeReads.Contains(with))
                {
                    var asked = TypeArgument(call) ?? call.ArgumentList.Arguments.Select(a => a.Expression).OfType<TypeOfExpressionSyntax>().Select(t => NameOf(t.Type)).FirstOrDefault();
                    if (asked is not null) _found._scans.Add((Plain(asked), Line(call)));
                    return;
                }

                if (!ByName.IsMatch(with)) return;
                var on = call.Expression is MemberAccessExpressionSyntax access ? TypeMeant(access.Expression) : null;
                foreach (var value in call.ArgumentList.Arguments.Select(a => a.Expression))
                {
                    if (NameIn(value) is not { } name) continue;
                    var lookup = new Lookup(name.Type ?? on, name.Start, name.End, name.Whole, with, Line(call));
                    if (!name.Whole && ByCallers(value) is { } pieces) _found._lookups.AddRange(EachOf(pieces).Select(p => lookup with { Parts = p }));
                    else _found._lookups.Add(lookup);
                    return;
                }

                if (!Reflection.Contains(with)) return;
                foreach (var value in call.ArgumentList.Arguments.Select(a => a.Expression))
                {
                    if (ByCallers(value) is not { } parts) continue;
                    foreach (var one in EachOf(parts)) _found._lookups.Add(new Lookup(on, "", "", false, with, Line(call)) { Parts = one });
                    return;
                }
            }

            /// <summary>One list for each text a piece can be: "|=PLC_|=OPC_" and "#0" give "=PLC_", "#0" and "=OPC_", "#0".</summary>
            static List<List<string>> EachOf(List<string> parts)
            {
                var all = new List<List<string>> { new() };
                foreach (var part in parts)
                {
                    var texts = part[0] == '|' ? part.Substring(1).Split('|') : new[] { part };
                    all = all.SelectMany(a => texts.Select(t => a.Append(t).ToList())).ToList();
                    if (all.Count > MaxTexts * 2) return new List<List<string>> { parts.Select(p => p[0] == '|' ? "*" : p).ToList() };
                }

                return all;
            }

            /// <summary>The texts a variable of the method can have, or a condition can give, as one piece; null when one of them is not known.</summary>
            static string? TextsOf(IEnumerable<ExpressionSyntax> values)
            {
                var texts = new List<string>();
                foreach (var value in values)
                {
                    if (value.IsKind(SyntaxKind.NullLiteralExpression) || value is ThrowExpressionSyntax) continue;
                    if (value is not LiteralExpressionSyntax { Token: { Value: string text } } || !text.All(c => char.IsLetterOrDigit(c) || c == '_')) return null;
                    if (text.Length > 0 && !texts.Contains("=" + text)) texts.Add("=" + text);
                }

                return texts.Count is 0 or > MaxTexts ? null : texts.Count == 1 ? texts[0] : "|" + string.Join("|", texts);
            }

            /// <summary>The pieces of a name that a text parameter of the method around it is a part of; null for any other value.</summary>
            List<string>? ByCallers(ExpressionSyntax value)
            {
                if (value is IdentifierNameSyntax { Identifier: { ValueText: var name } } && Parameters.IndexOf(name) is >= 0 and var at &&
                    ((BaseMethodDeclarationSyntax)_member).ParameterList.Parameters[at].Type?.ToString().TrimEnd('?') is not ("string" or "String")) return null; // the object, not the name
                return PartsOf(value) is { } parts && parts.Any(p => p[0] == '#') ? parts : null;
            }

            /// <summary>
            /// The pieces a name is put together from: a text as it is, "#0" for the first parameter of the method around it, "?Shop.kind"
            /// or "Tags.LOAD" for a field or constant, "*" for what nobody knows. Null when the value is no such name.
            /// </summary>
            List<string>? PartsOf(ExpressionSyntax value, int depth = 0)
            {
                switch (value)
                {
                    case LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression):
                        return text.Token.ValueText.Length == 0 ? new List<string>() : text.Token.ValueText.All(c => char.IsLetterOrDigit(c) || c == '_') ? new List<string> { "=" + text.Token.ValueText } : null;
                    case ParenthesizedExpressionSyntax inside:
                        return PartsOf(inside.Expression, depth);
                    case BinaryExpressionSyntax add when add.IsKind(SyntaxKind.AddExpression):
                        return PartsOf(add.Left, depth) is { } left && PartsOf(add.Right, depth) is { } right ? left.Concat(right).ToList() : null;
                    case InterpolatedStringExpressionSyntax text:
                        var pieces = new List<string>();
                        foreach (var content in text.Contents)
                        {
                            var piece = content is InterpolationSyntax { Expression: var filled } ? PartsOf(filled, depth)
                                : content is InterpolatedStringTextSyntax plain && plain.TextToken.ValueText.All(c => char.IsLetterOrDigit(c) || c == '_') ? new List<string> { "=" + plain.TextToken.ValueText } : null;
                            if (piece is null) return null;
                            pieces.AddRange(piece);
                        }

                        return pieces;
                    case ConditionalExpressionSyntax either:
                        return new List<string> { TextsOf(new[] { either.WhenTrue, either.WhenFalse }) ?? "*" };
                    case SwitchExpressionSyntax arms:
                        return new List<string> { TextsOf(arms.Arms.Select(a => a.Expression)) ?? "*" };
                    case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" or "Trim" } } } of }:
                        return PartsOf(of.Expression, depth);
                    case IdentifierNameSyntax name:
                        int at = Parameters.IndexOf(name.Identifier.ValueText);
                        if (at >= 0) return new List<string> { "#" + at };
                        // string prefix = null; if (type == "PLC") prefix = "PLC_"; else if ...
                        var set = _member.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is IdentifierNameSyntax to && to.Identifier.ValueText == name.Identifier.ValueText).Select(a => a.Right).ToList();
                        if (set.Count > 0 && (_locals.ContainsKey(name.Identifier.ValueText) || _hidden.Contains(name.Identifier.ValueText)))
                        {
                            if (_values.TryGetValue(name.Identifier.ValueText, out var first)) set.Insert(0, first);
                            return new List<string> { TextsOf(set) ?? "*" };
                        }

                        if (depth < 3 && _values.TryGetValue(name.Identifier.ValueText, out var given)) return PartsOf(given, depth + 1);
                        return new List<string> { TextOf(name) ?? "*" };
                    default:
                        return new List<string> { TextOf(value) ?? "*" };
                }
            }

            List<string> Parameters => _parameters ??= _member is BaseMethodDeclarationSyntax { ParameterList: { Parameters: var declared } } ? declared.Select(p => p.Identifier.ValueText).ToList() : new List<string>();

            List<string>? _parameters;

            /// <summary>A value that names a text: "=LOAD", a constant "Tags.LOAD", a field "?Shop.kind".</summary>
            string? TextOf(ExpressionSyntax value) => value switch
            {
                LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression) && Identifier.IsMatch(text.Token.ValueText) => "=" + text.Token.ValueText,
                InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "nameof" } }, ArgumentList: { Arguments: { Count: 1 } one } } =>
                    one[0].Expression is MemberAccessExpressionSyntax m ? "=" + m.Name.Identifier.ValueText : one[0].Expression is IdentifierNameSyntax n ? "=" + n.Identifier.ValueText : null,
                IdentifierNameSyntax name when !_locals.ContainsKey(name.Identifier.ValueText) && !_hidden.Contains(name.Identifier.ValueText) && !Parameters.Contains(name.Identifier.ValueText) => Elsewhere + _type + "." + name.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } own => Elsewhere + _type + "." + own.Name.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: SimpleNameSyntax or MemberAccessExpressionSyntax } constant when TypeNamed(constant.Expression) is { } type => type + "." + constant.Name.Identifier.ValueText,
                _ => null,
            };

            /// <summary>"Tags" and "Shop.Tags", as a constant is named with; not the name of a local.</summary>
            string? TypeNamed(ExpressionSyntax value)
            {
                var name = value is MemberAccessExpressionSyntax nested ? nested.Name.Identifier.ValueText : ((SimpleNameSyntax)value).Identifier.ValueText;
                return char.IsUpper(name[0]) && !_locals.ContainsKey(name) && !_hidden.Contains(name) ? name : null;
            }

            /// <summary>Kept for the calls of methods that look up what they are given; which ones do is known only with the index.</summary>
            void AddGiven(InvocationExpressionSyntax call)
            {
                var arguments = call.ArgumentList.Arguments;
                if (arguments.Count is 0 or > 12 || (call.Expression is MemberAccessExpressionSyntax a ? a.Name : call.Expression) is not SimpleNameSyntax called) return;
                var given = arguments.Select(x => TextOf(x.Expression)).ToList();
                if (given.Any(g => g is not null && g[0] != Elsewhere)) _found._given.Add(new Given(called.Identifier.ValueText, given, Line(call)));
            }

            /// <summary>"Name", nameof(X.Name), "On" + x, $"On{x}Async"; null for anything else.</summary>
            static (string? Type, string Start, string End, bool Whole)? NameIn(ExpressionSyntax value)
            {
                switch (value)
                {
                    case LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression) && Identifier.IsMatch(text.Token.ValueText):
                        return (null, text.Token.ValueText, "", true);
                    case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "nameof" } }, ArgumentList: { Arguments: { Count: 1 } one } }:
                        if (one[0].Expression is MemberAccessExpressionSyntax member) return (member.Expression is TypeSyntax t ? NameOf(t) : null, member.Name.Identifier.ValueText, "", true);
                        return one[0].Expression is IdentifierNameSyntax own ? (null, own.Identifier.ValueText, "", true) : null;
                    case BinaryExpressionSyntax add when add.IsKind(SyntaxKind.AddExpression):
                        return Part(Text(Leftmost(add)), Text(add.Right));
                    case InterpolatedStringExpressionSyntax { Contents: { Count: > 1 } parts }:
                        return Part((parts[0] as InterpolatedStringTextSyntax)?.TextToken.ValueText, (parts[parts.Count - 1] as InterpolatedStringTextSyntax)?.TextToken.ValueText);
                    default:
                        return null;
                }

                static (string?, string, string, bool)? Part(string? start, string? end) =>
                    (start ?? "").Length + (end ?? "").Length >= 2 && ((start ?? "") + (end ?? "")).All(c => char.IsLetterOrDigit(c) || c == '_') ? (null, start ?? "", end ?? "", false) : null;

                static string? Text(ExpressionSyntax e) => e is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression) ? l.Token.ValueText : null;

                static ExpressionSyntax Leftmost(BinaryExpressionSyntax add) => add.Left is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression) ? Leftmost(b) : add.Left;
            }

            /// <summary>The type a System.Type is of: typeof(X), GetType(), x.GetType(), or a local that was given one of them.</summary>
            string? TypeMeant(ExpressionSyntax value, int depth = 0)
            {
                switch (value)
                {
                    case TypeOfExpressionSyntax type:
                        return NameOf(type.Type);
                    case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "GetType" } } }:
                        return _type;
                    case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "GetType" } } } of } call:
                        if (of.Expression is ThisExpressionSyntax) return _type;
                        if (of.Expression.ToString() is not ("Type" or "System.Type")) return TypeOf(of.Expression);
                        var full = (call.ArgumentList.Arguments.FirstOrDefault()?.Expression as LiteralExpressionSyntax)?.Token.ValueText.Split(',')[0].Trim();
                        return string.IsNullOrEmpty(full) ? null : full!.Substring(full.LastIndexOfAny(new[] { '.', '+' }) + 1);
                    case IdentifierNameSyntax name when depth < 3 && _values.TryGetValue(name.Identifier.ValueText, out var given):
                        return TypeMeant(given, depth + 1);
                    default:
                        return null;
                }
            }

            void AddCall(InvocationExpressionSyntax call)
            {
                AddLookup(call);
                AddRegistered(call);
                AddGiven(call);
                switch (call.Expression)
                {
                    case SimpleNameSyntax name:
                        if (_members.ContainsKey(name.Identifier.ValueText)) _found._raises.Add((name.Identifier.ValueText, _type, Line(call)));
                        if (Known(name.Identifier.ValueText) || name.Identifier.ValueText == "nameof") return;
                        _found._calls.Add(new Call(_type, true, name.Identifier.ValueText, Line(call)));
                        break;
                    case MemberAccessExpressionSyntax access:
                        Add(access.Expression, access.Name.Identifier.ValueText);
                        break;
                    case MemberBindingExpressionSyntax binding when call.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault() is { } conditional:
                        Add(conditional.Expression, binding.Name.Identifier.ValueText);
                        break;
                }

                void Add(ExpressionSyntax on, string name)
                {
                    if (RaisedBy(call) is { } raised) _found._raises.Add((raised, _type, Line(call)));
                    bool own = on is ThisExpressionSyntax or BaseExpressionSyntax;
                    var type = own ? _type : TypeOf(on);
                    if (on is BaseExpressionSyntax) name = OfBase + name;
                    if ((type is not null && !IsVague(type)) || !Usual.Contains(name)) _found._calls.Add(new Call(type, own, name, Line(call)));
                }

                // "text.Trim()", where nothing in this file says what text is: not worth keeping for the few classes with a Trim of their own.
                static bool IsVague(string type) => type[0] == Elsewhere && char.IsLower(type[type.IndexOf('.') + 1]);

                bool Known(string name) => _functions.Contains(name) || _locals.ContainsKey(name) || _hidden.Contains(name);
            }

            /// <summary>Kept for every argument that could be a method; what is one is known only with the index.</summary>
            void AddHandler(ExpressionSyntax value, string? on, string? owner, string? to)
            {
                if (to == "nameof") return;
                if (value is IdentifierNameSyntax name && !_locals.ContainsKey(name.Identifier.ValueText) && !_hidden.Contains(name.Identifier.ValueText) && !_members.ContainsKey(name.Identifier.ValueText) &&
                    !_functions.Contains(name.Identifier.ValueText))
                {
                    _found._handlers.Add(new Handler(_type, true, name.Identifier.ValueText, on, owner, to, Line(value)));
                }
                else if (value is MemberAccessExpressionSyntax access)
                {
                    bool own = access.Expression is ThisExpressionSyntax or BaseExpressionSyntax;
                    if (!own && TypeOf(access.Expression) is null) return; // a value of something, more likely than a method
                    _found._handlers.Add(new Handler(own ? _type : TypeOf(access.Expression), own, access.Name.Identifier.ValueText, on, owner, to, Line(value)));
                }
            }

            /// <summary>The event or delegate of this class, in whichever part it is declared, that a call raises: Changed?.Invoke(this, e), this.Changed.Invoke(e).</summary>
            string? RaisedBy(InvocationExpressionSyntax call)
            {
                var on = call.Expression is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Invoke" } } } access ? access.Expression
                    : call.Expression is MemberBindingExpressionSyntax { Name: { Identifier: { ValueText: "Invoke" } } } && call.Parent is ConditionalAccessExpressionSyntax maybe ? maybe.Expression : null;
                var name = on is IdentifierNameSyntax plain ? plain.Identifier.ValueText : on is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } own ? own.Name.Identifier.ValueText : null;
                return name is null || (on is IdentifierNameSyntax && (_locals.ContainsKey(name) || _hidden.Contains(name))) ? null : name;
            }

            /// <summary>"x.Changed += (s, e) => { Take(e.Data); }" connects Take as "x.Changed += Take" does.</summary>
            void AddInline(AnonymousFunctionExpressionSyntax inline, ExpressionSyntax left)
            {
                var calls = (inline.Body is BlockSyntax block ? block.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression) : new[] { inline.Body as ExpressionSyntax }).OfType<InvocationExpressionSyntax>().ToList();
                if (calls.Count > 3) return; // more of a method of its own
                var (name, owner) = left is MemberAccessExpressionSyntax m ? (m.Name.Identifier.ValueText, m.Expression is ThisExpressionSyntax ? _type : TypeOf(m.Expression)) : (left.ToString(), _type);
                // Not what a handler inside of this one raises: that comes from the other event.
                foreach (var raise in inline.DescendantNodes(n => n is not AssignmentExpressionSyntax { Right: AnonymousFunctionExpressionSyntax } set || !set.IsKind(SyntaxKind.AddAssignmentExpression)).OfType<InvocationExpressionSyntax>()) if (RaisedBy(raise) is { } raised) _found._relays.Add((raised, name, owner, Line(raise)));
                foreach (var call in calls)
                {
                    if (call.Expression is IdentifierNameSyntax own && !_functions.Contains(own.Identifier.ValueText)) _found._handlers.Add(new Handler(_type, true, own.Identifier.ValueText, name, owner, null, Line(call)));
                    else if (call.Expression is MemberAccessExpressionSyntax on && on.Expression is ThisExpressionSyntax) _found._handlers.Add(new Handler(_type, true, on.Name.Identifier.ValueText, name, owner, null, Line(call)));
                    else if (call.Expression is MemberAccessExpressionSyntax other && TypeOf(other.Expression) is { } type) _found._handlers.Add(new Handler(type, false, other.Name.Identifier.ValueText, name, owner, null, Line(call)));
                }
            }

            void AddState(ExpressionSyntax left, ExpressionSyntax right)
            {
                var name = left is MemberAccessExpressionSyntax m ? m.Name.Identifier.ValueText : left is IdentifierNameSyntax i ? i.Identifier.ValueText : null;
                if (name is null) return;
                foreach (var value in right is ConditionalExpressionSyntax either ? new[] { either.WhenTrue, either.WhenFalse } : new[] { right })
                {
                    if (value is MemberAccessExpressionSyntax { Expression: TypeSyntax or MemberAccessExpressionSyntax } state && NameOfState(state.Expression) is { } type)
                    {
                        _found._states.Add((name, type, state.Name.Identifier.ValueText, Line(value)));
                    }
                }

                static string? NameOfState(ExpressionSyntax e) => e is MemberAccessExpressionSyntax nested ? nested.Name.Identifier.ValueText : e is TypeSyntax t ? NameOf(t) : null;
            }

            /// <summary>"Subscribe", and "Task.Run" for a static one.</summary>
            static string? Called(InvocationExpressionSyntax call) => call.Expression switch
            {
                MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "Task" or "ThreadPool" or "Dispatcher" } type } } a => type.ValueText + "." + a.Name.Identifier.ValueText,
                MemberAccessExpressionSyntax a => a.Name.Identifier.ValueText,
                SimpleNameSyntax s => s.Identifier.ValueText,
                _ => null,
            };

            static string? TypeArgument(InvocationExpressionSyntax call)
            {
                var name = call.Expression is MemberAccessExpressionSyntax access ? access.Name : call.Expression;
                return name is GenericNameSyntax { TypeArgumentList: { Arguments: { Count: 1 } one } } ? NameOf(one[0]) : null;
            }

            string? TypeOf(ExpressionSyntax value)
            {
                switch (value)
                {
                    case IdentifierNameSyntax name:
                        var text = name.Identifier.ValueText;
                        if (_hidden.Contains(text)) return null;
                        if (_locals.TryGetValue(text, out var local)) return local;
                        if (_members.TryGetValue(text, out var member)) return member;
                        return IsOwn(text) ? null : Elsewhere + _type + "." + text; // of another part of the class, or a static class
                    case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax } own:
                        return _members.TryGetValue(own.Name.Identifier.ValueText, out var field) ? field : IsOwn(own.Name.Identifier.ValueText) ? null : Elsewhere + _type + "." + own.Name.Identifier.ValueText;
                    case MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Value" } } } held when Element(held.Expression) is { } element:
                        return element;
                    case MemberAccessExpressionSyntax property:
                        return TypeOf(property.Expression) is { } of ? of + "." + property.Name.Identifier.ValueText : null;
                    case ElementAccessExpressionSyntax at:
                        return Element(at.Expression);
                    case AwaitExpressionSyntax wait:
                        return TypeOf(wait.Expression);
                    case ParenthesizedExpressionSyntax inside:
                        return TypeOf(inside.Expression);
                    case PostfixUnaryExpressionSyntax sure when sure.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                        return TypeOf(sure.Operand);
                    case BinaryExpressionSyntax either when either.IsKind(SyntaxKind.CoalesceExpression):
                        return TypeOf(either.Left);
                    case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call }:
                        if (OneOf.Contains(call.Name.Identifier.ValueText) && Element(call.Expression) is { } one) return one;
                        if (call.Name.Identifier.ValueText == "ConfigureAwait") return TypeOf(call.Expression);
                        if (call.Name is GenericNameSyntax { TypeArgumentList: { Arguments: { Count: 1 } asked } } && Resolves.IsMatch(call.Name.Identifier.ValueText)) return NameOf(asked[0]);
                        return (call.Expression is ThisExpressionSyntax or BaseExpressionSyntax ? _type : TypeOf(call.Expression)) is { } from ? from + "." + call.Name.Identifier.ValueText : null;
                    case InvocationExpressionSyntax { Expression: SimpleNameSyntax own } when !_functions.Contains(own.Identifier.ValueText):
                        return _type + "." + own.Identifier.ValueText;
                    default:
                        return Made(value);
                }
            }

            /// <summary>Declared in this part of the class, with a type that is none of the repository.</summary>
            bool IsOwn(string name) => (_own ??= new HashSet<string>(_declared.Members.SelectMany(m => m switch
            {
                PropertyDeclarationSyntax p => new[] { p.Identifier.ValueText },
                BaseFieldDeclarationSyntax f => f.Declaration.Variables.Select(v => v.Identifier.ValueText),
                _ => Enumerable.Empty<string>(),
            }), StringComparer.Ordinal)).Contains(name);

            HashSet<string>? _own;

            /// <summary>What the collection holds that a value is; null when it is none, or the file does not say it.</summary>
            string? Element(ExpressionSyntax value) => value switch
            {
                IdentifierNameSyntax name => _elements.TryGetValue(name.Identifier.ValueText, out var held) ? held : null,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } own => _elements.TryGetValue(own.Name.Identifier.ValueText, out var held) ? held : null,
                MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Values" } } } values => Element(values.Expression),
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } when SameElements.Contains(call.Name.Identifier.ValueText) => Element(call.Expression),
                ElementAccessExpressionSyntax => null,
                ParenthesizedExpressionSyntax inside => Element(inside.Expression),
                ObjectCreationExpressionSyntax made => ElementOf(made.Type),
                ArrayCreationExpressionSyntax made => ElementOf(made.Type),
                _ => null,
            };

            /// <summary>The parameter of a lambda that a collection is asked with: _handlers.First(h => h.CanTake(x)).</summary>
            string? GivenTo(ParameterSyntax parameter)
            {
                var lambda = parameter.Parent is SimpleLambdaExpressionSyntax simple ? simple : parameter.Parent?.Parent as LambdaExpressionSyntax;
                return lambda?.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax on } } } ? Element(on.Expression) : null;
            }

            void Holds(SyntaxToken name, string? element)
            {
                if (element is null) _elements.Remove(name.ValueText); // it hides the field of this name
                else _elements[name.ValueText] = element;
            }
        }
    }
}
