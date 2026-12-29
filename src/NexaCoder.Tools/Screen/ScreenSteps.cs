using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexaCoder.Tools.Screen
{
    /// <summary>One thing to do in a window: a control by its number in the last reading or by its name, and what to do with it.</summary>
    sealed record ScreenStep(string Do, int? Element, string Name, string Text)
    {
        /// <summary>The control as the last reading had it, to say what is meant and to notice when another one stands there now.</summary>
        public JsonObject? Known { get; init; }

        /// <summary>A place in percent of the picture of the window, from the left and from the top.</summary>
        public (double X, double Y)? At { get; init; }

        public string KnownName => (string?)Known?["name"] ?? Name;

        /// <summary>For the user who is asked, such as: type "302" into "Temp 1" #txtTemp1.</summary>
        public string Told
        {
            get
            {
                if (At is { } place) return string.Format(CultureInfo.InvariantCulture, "press the place {0}%, {1}% of the window", place.X, place.Y);
                var id = (string?)Known?["id"] ?? "";
                var what = (KnownName.Length > 0 ? $"\"{KnownName}\"" : id.Length > 0 ? "" : $"the {(string?)Known?["kind"] ?? "control"} {Element}") + (id.Length > 0 ? (KnownName.Length > 0 ? " #" : "#") + id : "");
                return Do switch
                {
                    "type" => $"type \"{Text}\" into {what}",
                    "choose" => $"choose \"{Text}\" in {what}",
                    "check" => $"switch {what} on",
                    "uncheck" => $"switch {what} off",
                    "wait" => $"wait {Text} s",
                    _ => $"{Do} {what}",
                };
            }
        }

        /// <summary>Pressing this can start a machine, or do what cannot be taken back: the user is asked every time. What a drawn place does is not known.</summary>
        public bool Risky => At is not null || (string?)Known?["kind"] == "drawntext" ||
            (Do is "press" or "check" or "uncheck" && (Risk.IsMatch(Words(KnownName)) || Risk.IsMatch(Words((string?)Known?["id"] ?? ""))));

        /// <summary>For the helper.</summary>
        public JsonObject ToJson()
        {
            var step = new JsonObject { ["do"] = Do == "uncheck" ? "check" : Do };
            if (Do == "wait")
            {
                step["ms"] = (int)(double.Parse(Text, CultureInfo.InvariantCulture) * 1000);
                return step;
            }

            if (At is { } place)
            {
                step["x"] = place.X;
                step["y"] = place.Y;
                return step;
            }

            if (Element is int number) step["element"] = number;

            // A combo box can have what is chosen as its name, which changes.
            var name = Element is null ? Name : (string?)Known?["kind"] == "combobox" ? "" : KnownName;
            if (name.Length > 0) step["name"] = name;
            if (Do is "type" or "choose") step["text"] = Text;
            if (Do is "check" or "uncheck") step["on"] = Do == "check";
            return step;
        }

        static string Words(string name) => Regex.Replace(name, @"(?<=[a-z0-9])(?=[A-Z])|_", " ");

        static readonly Regex Risk = new(
            @"\b(start|stop|run|execute|abort|reset|init|initiali[sz]e|delete|remove|erase|clear|format|send|submit|publish|post|pay|buy|order|transfer|sign|shut\s?down|restart|reboot|home|origin|move|jog|vent|pump|purge|load|unload|emergency|emo|ems|yes|ok)\b" +
            "|시작|정지|중지|실행|가동|삭제|제거|지우기|초기화|리셋|전송|보내기|제출|게시|결제|구매|주문|송금|이체|서명|종료|재시작|원점|이동|조그|배기|펌프|퍼지|로드|비상|확인|^\\s*(예|네)\\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>The steps as the model writes them, one per line: type 4 = 302, press "Save", choose 9 = RCP-B.</summary>
    static class ScreenSteps
    {
        public const int Max = 8;
        const int MaxWait = 5;

        static readonly Regex Line = new(@"^(?:[-*]\s+|\d+[.)]\s+)?(?<do>[A-Za-z]+)\s+(?:(?:on|in|into|the|control|element|button)\s+)*(?:\[(?<n>\d+)\]|#?(?<n>\d+)(?![\w.])|""(?<name>[^""]+)""|'(?<name>[^']+)'|(?<name>[^=:]+?))\s*(?:(?:=|:|\bto\b|\bwith\b)\s*(?<text>.*))?$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        static readonly Dictionary<string, string> Verbs = new(StringComparer.OrdinalIgnoreCase)
        {
            ["press"] = "press", ["click"] = "press", ["push"] = "press", ["tap"] = "press",
            ["type"] = "type", ["fill"] = "type", ["set"] = "type", ["enter"] = "type", ["write"] = "type", ["input"] = "type",
            ["choose"] = "choose", ["select"] = "choose", ["pick"] = "choose",
            ["check"] = "check", ["tick"] = "check", ["uncheck"] = "uncheck", ["untick"] = "uncheck",
            ["open"] = "open", ["expand"] = "open", ["close"] = "close", ["collapse"] = "close", ["wait"] = "wait",
        };

        /// <summary>Models send one text with lines, or a list of lines.</summary>
        public static List<ScreenStep> Parse(JsonNode? given)
        {
            if (given is JsonValue value && value.TryGetValue<string>(out var one) && one.TrimStart().StartsWith("[\"", StringComparison.Ordinal))
            {
                try
                {
                    given = JsonNode.Parse(one);
                }
                catch (System.Text.Json.JsonException)
                {
                    // Then it is a line that starts with a bracket.
                }
            }

            var lines = given switch
            {
                JsonArray list => list.Select(l => l is JsonValue v && v.TryGetValue<string>(out var s) ? s : l?.ToJsonString() ?? ""),
                JsonValue v when v.TryGetValue<string>(out var s) => s.Split('\n'),
                _ => Array.Empty<string>(),
            };
            var steps = lines.Select(l => l.Trim().TrimEnd(';')).Where(l => l.Length > 0).Select(One).ToList();
            if (steps.Count == 0) throw new ScreenException("steps is empty. " + Form);
            if (steps.Count > Max) throw new ScreenException($"{steps.Count} steps are too many: at most {Max} at once, then look at what changed.");
            return steps;
        }

        const string Form = "Write one step per line: press 5, press \"Save\", type 4 = 302, choose 9 = RCP-B, check 6, uncheck 6, open 12, close 12, wait 2.";

        static readonly Regex Place = new(@"^(?:[-*]\s+|\d+[.)]\s+)?(?:press|click|push|tap)\s+(?:(?:at|on|the|place|point)\s+)*\(?(?<x>\d{1,3}(?:\.\d+)?)\s*%?\s*[,;/x ]\s*(?<y>\d{1,3}(?:\.\d+)?)\s*%\)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static ScreenStep One(string line)
        {
            if (Place.Match(line) is { Success: true } at)
            {
                double x = double.Parse(at.Groups["x"].Value, CultureInfo.InvariantCulture), y = double.Parse(at.Groups["y"].Value, CultureInfo.InvariantCulture);
                if (x > 100 || y > 100) throw new ScreenException($"\"{line}\" is outside of the window: 0% to 100%, from the left and from the top.");
                return new ScreenStep("press", null, "", "") { At = (x, y) };
            }

            var match = Line.Match(line);
            if (!match.Success || !Verbs.TryGetValue(match.Groups["do"].Value, out var what)) throw new ScreenException($"\"{line}\" is no step. {Form}");
            int? number = match.Groups["n"].Success && int.TryParse(match.Groups["n"].Value, out int n) ? n : null;
            var name = match.Groups["name"].Value.Trim();
            var text = match.Groups["text"].Success ? Unquoted(match.Groups["text"].Value.Trim()) : null;
            if (what == "wait")
            {
                var seconds = match.Groups["n"].Success ? match.Groups["n"].Value : name.TrimEnd('s', ' ');
                if (!double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out double wait) || wait < 0) throw new ScreenException($"\"{line}\" is no step: write wait 2, in seconds.");
                return new ScreenStep(what, null, "", Math.Min(MaxWait, wait).ToString(CultureInfo.InvariantCulture));
            }

            // "select 14" without a choice is a tab, a row or an option.
            if (what == "choose" && text is null) what = "press";
            if (what is "type" && text is null) throw new ScreenException($"\"{line}\" does not say what to type: write {match.Groups["do"].Value} {(number is null ? "\"" + name + "\"" : number.ToString())} = the text.");
            return new ScreenStep(what, number, name, text ?? "");
        }

        static string Unquoted(string text) => text.Length > 1 && text[0] == text[text.Length - 1] && text[0] is '"' or '\'' && text.Length > 1 ? text.Substring(1, text.Length - 2) : text;
    }
}
