using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace NexaCoder.Core.Config
{
    /// <summary>JSON-compatible YAML configuration. No tags, aliases, merge keys, duplicates or multiple documents.</summary>
    internal static class YamlConfig
    {
        const int MaxBytes = 1024 * 1024;
        const int MaxNodes = 10000;
        static readonly Regex Number = new(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant);

        public static JsonObject Read(string path)
        {
            if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException("YAML configuration exceeds 1 MiB.");
            var text = File.ReadAllText(path);
            if (text.Length > MaxBytes) throw new InvalidDataException("YAML configuration exceeds the size limit.");
            try
            {
                var parser = new Parser(new StringReader(text));
                parser.Consume<StreamStart>();
                parser.Consume<DocumentStart>();
                int nodes = 0;
                var result = ReadNode(parser, 0, ref nodes);
                parser.Consume<DocumentEnd>();
                parser.Consume<StreamEnd>();
                return result as JsonObject ?? throw new InvalidDataException("YAML configuration root must be a mapping.");
            }
            catch (YamlException ex) { throw new InvalidDataException($"line {ex.Start.Line}: {ex.Message}", ex); }
        }

        static InvalidDataException At(ParsingEvent place, string problem) => new($"line {place.Start.Line}: {problem}");

        static void Check(NodeEvent node)
        {
            if (!node.Anchor.IsEmpty || !node.Tag.IsEmpty) throw At(node, "YAML anchors (&) and tags (!) are not supported here.");
        }

        static JsonNode? ReadNode(IParser parser, int depth, ref int nodes)
        {
            if (depth > 32 || ++nodes > MaxNodes) throw new InvalidDataException("YAML configuration exceeds the depth or node limit.");
            if (parser.TryConsume<Scalar>(out var scalar))
            {
                Check(scalar);
                if (scalar.Style != ScalarStyle.Plain) return JsonValue.Create(scalar.Value);
                var value = scalar.Value;
                if (value.Length == 0 || value == "~" || value.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
                if (bool.TryParse(value, out var boolean)) return JsonValue.Create(boolean);
                if (Number.IsMatch(value)) return JsonNode.Parse(value);
                return JsonValue.Create(value);
            }
            if (parser.TryConsume<MappingStart>(out var start))
            {
                Check(start);
                var map = new JsonObject();
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    if (++nodes > MaxNodes) throw new InvalidDataException("YAML configuration exceeds the node limit.");
                    var key = parser.Consume<Scalar>();
                    Check(key);
                    if (string.IsNullOrWhiteSpace(key.Value) || key.Value == "<<") throw At(key, "a key is empty or a merge key (<<), which is not supported here.");
                    if (!keys.Add(key.Value)) throw At(key, $"'{key.Value}' is there twice.");
                    map.Add(key.Value, ReadNode(parser, depth + 1, ref nodes));
                }
                return map;
            }
            if (parser.TryConsume<SequenceStart>(out var sequence))
            {
                Check(sequence);
                var list = new JsonArray();
                while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(ReadNode(parser, depth + 1, ref nodes));
                return list;
            }
            throw parser.Current is { } other ? At(other, "only mappings, lists and plain values are supported here, no aliases (*).") : new InvalidDataException("the file ends in the middle.");
        }
    }
}
