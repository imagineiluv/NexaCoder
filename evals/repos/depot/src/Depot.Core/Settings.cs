using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Depot.Core
{
    /// <summary>
    /// Settings by key. A value is looked up in the environment (DEPOT_ and the key in capitals, dots as underscores), then in
    /// the values set or loaded from depot.ini, then in SettingDefaults.
    /// </summary>
    public sealed class Settings
    {
        readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        readonly Func<string, string?> _environment;

        public Settings(Func<string, string?>? environment = null) => _environment = environment ?? Environment.GetEnvironmentVariable;

        public void Set(string key, string value) => _values[key] = value;

        public string? Find(string key)
        {
            var name = "DEPOT_" + key.Replace('.', '_').ToUpperInvariant();
            if (_environment(name) is { Length: > 0 } fromEnvironment) return fromEnvironment;
            if (_values.TryGetValue(key, out var value)) return value;
            return SettingDefaults.Values.TryGetValue(key, out var standard) ? standard : null;
        }

        public decimal Number(string key)
        {
            var text = Find(key) ?? throw new DomainException("SETTING_MISSING", $"The setting {key} has no value.");
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                ? number
                : throw new DomainException("SETTING_INVALID", $"The setting {key} is not a number: {text}");
        }

        public int Whole(string key) => (int)Number(key);

        public bool Flag(string key) => Find(key) is { } text && (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase));

        /// <summary>Reads "key = value" lines; lines starting with # or ; are comments, [section] puts "section." before the keys.</summary>
        public void Load(TextReader reader)
        {
            string prefix = "";
            int number = 0;
            while (reader.ReadLine() is { } raw)
            {
                number++;
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    prefix = line.Substring(1, line.Length - 2).Trim() + ".";
                    continue;
                }

                int equals = line.IndexOf('=');
                if (equals <= 0) throw new DomainException("SETTING_SYNTAX", $"Line {number} is not 'key = value': {line}");
                Set(prefix + line.Substring(0, equals).Trim(), line.Substring(equals + 1).Trim());
            }
        }
    }
}
