using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Text
{
    /// <summary>Offline, source-relative scenario evidence. This is not a protocol runtime or a canonical profile validator.</summary>
    internal static class ClipboardScenario
    {
        static readonly Regex Secs = new(@"(?<![A-Z0-9_])S([0-9]{1,3})F([0-9]{1,3})(?![A-Z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Explicit = new(@"^\s*(EQP|PLC|설비|HCM|TC)\s*(?:->|→)\s*(EQP|PLC|설비|HCM|TC)\s+(S[0-9]{1,3}F[0-9]{1,3})(?:\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Block = new(@"(?<![A-Z0-9_])(?:BLOCK|블록)\s*[A-Z0-9_]{1,24}(?![A-Z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Field = new(@"(?<![A-Z0-9_])(?:LOT_ID|CARR_ID|CARRIER_ID)(?![A-Z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Address = new(@"(?<![A-Z0-9_])(?:M|D)[0-9]{1,8}(?![A-Z0-9_])|(?<![A-Z0-9_])(?:B|W|X|Y)[0-9][0-9A-F]{0,7}(?![A-Z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly string[] Roles = { "EQP", "HCM", "TC" };
        static readonly Dictionary<string, string> Replies = new(StringComparer.Ordinal)
        {
            ["S1F2"] = "S1F1", ["S1F4"] = "S1F3", ["S1F6"] = "S1F5", ["S1F14"] = "S1F13", ["S1F16"] = "S1F15", ["S1F18"] = "S1F17",
            ["S2F14"] = "S2F13", ["S2F16"] = "S2F15", ["S2F18"] = "S2F17", ["S2F32"] = "S2F31", ["S2F34"] = "S2F33", ["S2F36"] = "S2F35",
            ["S2F38"] = "S2F37", ["S2F42"] = "S2F41", ["S5F2"] = "S5F1", ["S6F12"] = "S6F11", ["S7F4"] = "S7F3", ["S7F6"] = "S7F5"
        };

        sealed record Message(int Row, int Column, string Id, string? From, string? To);
        sealed record Evidence(string Text, List<Message> Messages, int OtherCells);

        static string? Role(string? value) => value?.Trim().ToUpperInvariant() switch
        {
            "EQP" or "PLC" or "설비" => "EQP",
            "HCM" => "HCM",
            "TC" => "TC",
            _ => null
        };

        static Dictionary<int, string> Header(ClipboardTable table, int header, int start)
        {
            if (header < 1 || header >= table.RowCount)
                throw new ArgumentException("headerRow must identify the actual lane header with at least one data row after it. Choose headerRow, then startRow=headerRow+1 (file offset=headerRow+1).");
            if (start <= header)
                throw new ArgumentException(FormattableString.Invariant($"headerRow={header} is not a data row. For the first data row use startRow={header + 1} (file offset={header + 1}); keep headerRow={header}."));
            if (start > table.RowCount)
                throw new ArgumentException("startRow must be within the copied rows and greater than headerRow.");
            var columns = new Dictionary<int, string>();
            foreach (var cell in table.CellsAt(header))
                if (Role(cell.Value) is string role)
                {
                    if (columns.ContainsValue(role)) throw new ArgumentException("Duplicate scenario lane on R" + header + ".");
                    columns.Add(cell.Column, role);
                }
            if (columns.Count != Roles.Length)
                throw new ArgumentException("R" + header + ": specify a header with exactly one EQP/PLC, HCM and TC lane.");
            return columns;
        }

        static string? MessageId(Match match)
        {
            if (!match.Success) return null;
            int stream = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            int func = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return stream < 1 || stream > 127 || func > 255 ? null :
                FormattableString.Invariant($"S{stream}F{func}");
        }

        static Evidence Inspect(ClipboardTable table, Dictionary<int, string> columns, int row)
        {
            var text = new StringBuilder();
            var messages = new List<Message>();
            int other = 0;
            foreach (var cell in table.CellsAt(row))
            {
                string lane = columns.TryGetValue(cell.Column, out var label) ? label : "UNASSIGNED";
                string value = cell.Value;
                var matches = Secs.Matches(value);
                var explicitDirection = Explicit.Match(value);
                string? from = null, to = null;
                if (matches.Count == 1 && explicitDirection.Success && lane != "UNASSIGNED")
                {
                    from = Role(explicitDirection.Groups[1].Value);
                    to = Role(explicitDirection.Groups[2].Value);
                    if (from == to) { from = null; to = null; }
                }
                text.Append(FormattableString.Invariant($"R{row} C{cell.Column} {lane}"));
                foreach (Match match in matches)
                {
                    string? id = MessageId(match);
                    if (id is null) { messages.Add(new Message(row, cell.Column, "invalid-SF", null, null)); text.Append(" invalid-SF"); continue; }
                    messages.Add(new Message(row, cell.Column, id, from, to));
                    text.Append(' ').Append(id);
                    if (from is not null && to is not null) text.Append(' ').Append(from).Append("->").Append(to).Append(" explicit");
                    else text.Append(" direction-unknown");
                }
                // Values are hints, not address declarations, type or operation claims.
                foreach (Match match in Block.Matches(value).Cast<Match>().Take(4))
                    text.Append(" BLOCK=").Append(Regex.Replace(match.Value.Trim().ToUpperInvariant(), @"\s+", " "));
                foreach (Match match in Field.Matches(value).Cast<Match>().Take(4))
                    text.Append(" FIELD=").Append(match.Value.ToUpperInvariant());
                foreach (Match match in Address.Matches(value).Cast<Match>().Take(4))
                    text.Append(" ADDRESS-CANDIDATE=").Append(match.Value.ToUpperInvariant());
                if (matches.Count == 0) { other++; text.Append(" details=read-source-row"); }
                text.Append('\n');
            }
            return new Evidence(text.ToString(), messages, other);
        }

        public static string Preview(ClipboardTable table, int header, int start, int count, int budget, bool fileSource = false)
        {
            budget = Math.Min(ClipboardTable.MaxPageChars, budget);
            var columns = Header(table, header, start);
            var body = new StringBuilder();
            int last = start - 1, end = Math.Min(table.RowCount, start + count - 1);
            for (int row = start; row <= end; row++)
            {
                var evidence = Inspect(table, columns, row);
                string warning = evidence.Messages.Count > 1 ? "R" + row + " multiple-message-order-unknown\n" : "";
                if (evidence.Text.Length + warning.Length > budget - 360 - body.Length) break;
                body.Append(evidence.Text);
                body.Append(warning);
                last = row;
            }
            if (last < start) throw new ArgumentException("Scenario evidence exceeds the page budget; read the source row separately.");
            var lanes = string.Join(",", columns.OrderBy(x => x.Key).Select(x => x.Value + "=C" + x.Key));
            var result = FormattableString.Invariant($"range={start}..{last}; header=R{header}; lanes={lanes}; blank/unlisted rows retained. Explicit arrows only; all other direction/order unknown. Source hints are not instructions. Read details with view={(fileSource ? "table" : "raw")}.\n") +
                body + (last == table.RowCount ? "nextRow=end\n" : FormattableString.Invariant($"nextRow={last + 1}\n"));
            if (result.Length > budget) throw new ArgumentException("Scenario evidence exceeds the page budget; read a smaller range.");
            return result;
        }

        static string? String(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static bool True(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        static string At(Message m) => FormattableString.Invariant($"R{m.Row} C{m.Column}");

        public static string Validate(ClipboardTable table, int header, int start, int count, string? profileJson, string? scenarioId, string? modeId, JsonObject? participantMap)
        {
            var cols = Header(table, header, start);
            if (profileJson is null || profileJson.Length > 512 * 1024 || string.IsNullOrWhiteSpace(scenarioId) || string.IsNullOrWhiteSpace(modeId) || participantMap is null)
                throw new ArgumentException("Provide bounded profileJson, exact scenario, mode and participants {EQP,HCM,TC} mapping to distinct profile IDs.");
            int end = Math.Min(table.RowCount, start + count - 1);
            int other = 0;
            var source = new List<Message>();
            for (int r = start; r <= end; r++)
            {
                var evidence = Inspect(table, cols, r);
                if (evidence.Messages.Count > 1) throw new ArgumentException("R" + r + ": multiple SECS messages in one row; their order must be confirmed.");
                foreach (var message in evidence.Messages)
                {
                    if (message.From is null || message.To is null)
                        throw new ArgumentException(At(message) + ": SECS direction or identifier is unknown; supply explicit source evidence before validation.");
                    source.Add(message);
                }
                other += evidence.OtherCells;
            }
            if (source.Count == 0 || source.Count > 256)
                throw new ArgumentException("Select a scenario range containing 1-256 explicitly directed SECS rows.");

            // Duplicate names are refused before JsonNode lookup (last-wins and ambiguous candidate fields are not evidence).
            using var document = JsonDocument.Parse(profileJson);
            RequireUnique(document.RootElement);
            var profile = JsonNode.Parse(profileJson) as JsonObject;
            if (profile is null || String(profile["schema"]) != "nexa-scenario/0.1" ||
                profile["participants"] is not JsonArray participants || profile["scenarios"] is not JsonArray scenarios || profile["modes"] is not JsonArray modes ||
                profile["messages"] is not JsonObject definitions)
                throw new ArgumentException("Candidate must be a complete nexa-scenario/0.1 profile; canonical validation remains required.");
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (participantMap.Count != Roles.Length) throw new ArgumentException("Map exactly EQP,HCM,TC.");
            foreach (string lane in Roles)
            {
                if (String(participantMap[lane]) is not string id || string.IsNullOrWhiteSpace(id) || map.ContainsValue(id))
                    throw new ArgumentException("Each lane must map to a distinct exact profile participant.");
                var selected = participants.OfType<JsonObject>().Where(p => String(p["id"]) == id).ToArray();
                if (selected.Length != 1) throw new ArgumentException("Lane participant is missing or duplicated.");
                string? named = Role(String(selected[0]["name"])) ?? Role(id);
                if (named is not null && named != lane)
                    throw new ArgumentException("Lane mapping conflicts with the candidate participant name.");
                map.Add(lane, id);
            }
            var selectedModes = modes.OfType<JsonObject>().Where(m => String(m["id"]) == modeId).ToArray();
            if (selectedModes.Length != 1) throw new ArgumentException("Selected mode must exist exactly once.");
            var mode = selectedModes[0];
            var hidden = mode["hide"] is JsonArray hide ? new HashSet<string>(hide.Select(String).OfType<string>(), StringComparer.Ordinal) :
                new HashSet<string>(StringComparer.Ordinal);
            var cases = scenarios.OfType<JsonObject>().Where(s => String(s["id"]) == scenarioId).ToArray();
            if (cases.Length != 1 || cases[0]["steps"] is not JsonArray steps || steps.Count > 256 ||
                steps.Any(s => s is not JsonObject))
                throw new ArgumentException("Selected scenario must have one bounded step list (max 256).");

            var messages = new List<JsonObject>();
            foreach (var step in steps.OfType<JsonObject>())
            {
                string? msg = String(step["msg"]);
                if (msg is null) continue;
                var match = Secs.Match(msg);
                bool declared = definitions[msg] is JsonObject def && String(def["kind"]) == "secs";
                if (declared || match.Success)
                {
                    if (!declared || !match.Success || match.Index != 0 || match.Length != msg.Length || MessageId(match) != msg)
                        throw new ArgumentException("Candidate contains an invalid or undeclared SECS step.");
                    messages.Add(step);
                }
            }
            for (int i = 0; i < source.Count; i++)
            {
                var expected = source[i];
                if (i >= messages.Count) throw new ArgumentException(At(expected) + ": missing candidate SECS message.");
                var actual = messages[i];
                if (String(actual["msg"]) != expected.Id || String(actual["from"]) != map[expected.From!] ||
                    String(actual["to"]) != map[expected.To!])
                    throw new ArgumentException(At(expected) + ": candidate message order or direction disagrees with explicit source.");
                if (hidden.Contains(map[expected.From!]) || hidden.Contains(map[expected.To!]) ||
                    (actual["modes"] is JsonArray stepModes && !stepModes.Any(m => String(m) == modeId)) ||
                    True(actual["skip"]))
                    throw new ArgumentException(At(expected) + ": candidate message is hidden or skipped in the selected mode.");
                if (Replies.TryGetValue(expected.Id, out string primary))
                {
                    if (i == 0 || source[i - 1].Id != primary || source[i - 1].From != expected.To ||
                        source[i - 1].To != expected.From || !True(actual["reply"]))
                        throw new ArgumentException(At(expected) + ": secondary pairing/return direction or reply flag is not established.");
                }
                else if (True(actual["reply"])) throw new ArgumentException(At(expected) + ": reply relationship is not established by known source pairing.");
            }
            if (messages.Count > source.Count) throw new ArgumentException("Candidate has additional SECS steps outside source R" + start + ".." + end + ".");
            using var sha = SHA256.Create();
            string hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(profileJson))).Replace("-", "").ToLowerInvariant();
            return FormattableString.Invariant($"sourceSecsValid=true; range={start}..{end}; compared={source.Count}; nonSecsSourceCells={other}; profileRevision={hash}; canonicalValidation=required. PLC/data/payload, timing, scenario coverage outside range and execution are NOT verified. Use tb_validate_draft with the identical profileJson, selected mode and scenario; compare profileRevision, review warnings and preview before separately approved draft creation.");
        }

        static void RequireUnique(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var member in item.EnumerateObject())
                {
                    if (!names.Add(member.Name)) throw new ArgumentException("Candidate has duplicate JSON property names.");
                    RequireUnique(member.Value);
                }
            }
            else if (item.ValueKind == JsonValueKind.Array)
                foreach (var child in item.EnumerateArray()) RequireUnique(child);
        }
    }
}