using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace StigGpoManager.Core
{
    /// <summary>
    /// A security template (GptTmpl.inf): sections of key = value lines, kept in their original order so a write
    /// changes only the lines it means to.
    /// </summary>
    public sealed class SecTemplate
    {
        private sealed class Section { public string Name; public List<KeyValuePair<string, string>> Lines = new List<KeyValuePair<string, string>>(); }
        private readonly List<Section> _sections = new List<Section>();

        public static SecTemplate Parse(string text)
        {
            var t = new SecTemplate();
            Section cur = null;
            foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.Trim().TrimStart('﻿');
                if (line.Length == 0 || line.StartsWith(";")) continue;
                if (line.StartsWith("[") && line.EndsWith("]")) { cur = t.GetOrAdd(line.Substring(1, line.Length - 2)); continue; }
                if (cur == null) continue;
                var eq = line.IndexOf('=');
                if (eq < 0) cur.Lines.Add(new KeyValuePair<string, string>(line, null));
                else cur.Lines.Add(new KeyValuePair<string, string>(line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim()));
            }
            return t;
        }

        /// <summary>An empty template with the header Windows writes.</summary>
        public static SecTemplate New()
        {
            var t = new SecTemplate();
            t.Set("Unicode", "Unicode", "yes");
            t.Set("Version", "signature", "\"$CHICAGO$\"");
            t.Set("Version", "Revision", "1");
            return t;
        }

        private Section GetOrAdd(string name)
        {
            var s = _sections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (s == null) _sections.Add(s = new Section { Name = name });
            return s;
        }

        public string Get(string section, string key)
        {
            var s = _sections.FirstOrDefault(x => string.Equals(x.Name, section, StringComparison.OrdinalIgnoreCase));
            if (s == null) return null;
            foreach (var l in s.Lines) if (string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase)) return l.Value ?? "";
            return null;
        }

        public void Set(string section, string key, string value)
        {
            var s = GetOrAdd(section);
            var i = s.Lines.FindIndex(l => string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase));
            var kv = new KeyValuePair<string, string>(key, value);
            if (i >= 0) s.Lines[i] = kv; else s.Lines.Add(kv);
        }

        public bool Remove(string section, string key)
        {
            var s = _sections.FirstOrDefault(x => string.Equals(x.Name, section, StringComparison.OrdinalIgnoreCase));
            return s != null && s.Lines.RemoveAll(l => string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase)) > 0;
        }

        public override string ToString()
        {
            var sb = new StringBuilder();
            foreach (var s in _sections)
            {
                sb.Append('[').Append(s.Name).Append("]\r\n");
                foreach (var l in s.Lines) sb.Append(l.Value == null ? l.Key : l.Key + " = " + l.Value).Append("\r\n");
            }
            return sb.ToString();
        }

        /// <summary>"*S-1-5-32-544,*S-1-5-32-555" -> entries (order kept).</summary>
        public static List<string> SplitList(string value) =>
            (value ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        /// <summary>Where a parsed GPO report setting lives in GptTmpl.inf, or null if it is not a security template setting.</summary>
        public static (string section, string key)? LocationOf(GpoSetting s)
        {
            if (s == null || !string.Equals(s.Scope, "Computer", StringComparison.OrdinalIgnoreCase)) return null;
            var parts = SiteAnalyzer.BaseKey(s.Key).Split('|');
            if (parts.Length < 4) return null;
            var category = parts[2];
            var id = string.Join("|", parts.Skip(3));
            switch (category.ToLowerInvariant())
            {
                case "userrightsassignment": return ("Privilege Rights", id);
                case "account":
                {
                    var slash = id.IndexOf('/');
                    var type = slash < 0 ? "" : id.Substring(0, slash);
                    var name = slash < 0 ? id : id.Substring(slash + 1);
                    return (type.StartsWith("Kerberos", StringComparison.OrdinalIgnoreCase) ? "Kerberos Policy" : "System Access", name);
                }
                case "securityoptions":
                    return id.StartsWith("MACHINE\\", StringComparison.OrdinalIgnoreCase) ? ("Registry Values", id) : ("System Access", id);
                case "eventlog":
                {
                    var slash = id.IndexOf('/');
                    if (slash < 0) return null;
                    return (id.Substring(0, slash) + " Log", id.Substring(slash + 1));
                }
                case "audit": return ("Event Audit", id);
                case "restrictedgroups":
                    return id.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) ? ("Group Membership", "*" + id + "__Members") : ((string, string)?)null;
                default: return null;
            }
        }

        public static bool IsListSection(string section) =>
            string.Equals(section, "Privilege Rights", StringComparison.OrdinalIgnoreCase) || string.Equals(section, "Group Membership", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>GPO version and client-side extension bookkeeping that must change with a SYSVOL edit.</summary>
    public static class GpoVersion
    {
        public const string SecurityCse = "[{827D319E-6EAC-11D2-A4EA-00C04F79F83A}{803E14A0-B4FB-11D0-A0D0-00A0C90F574B}]";

        /// <summary>Adds one to the computer half (low 16 bits) of a GPO version number.</summary>
        public static int BumpMachine(int version)
        {
            int user = (int)((uint)version >> 16), machine = version & 0xFFFF;
            machine = machine >= 0xFFFF ? 1 : machine + 1;
            return (user << 16) | machine;
        }

        /// <summary>gPCMachineExtensionNames with <paramref name="cse"/> present; entries kept sorted as Windows expects.</summary>
        public static string AddExtension(string existing, string cse)
        {
            var list = new List<string>();
            var s = existing ?? "";
            int i = 0;
            while ((i = s.IndexOf('[', i)) >= 0)
            {
                var j = s.IndexOf(']', i);
                if (j < 0) break;
                list.Add(s.Substring(i, j - i + 1));
                i = j + 1;
            }
            if (!list.Any(x => string.Equals(x, cse, StringComparison.OrdinalIgnoreCase))) list.Add(cse);
            return string.Concat(list.OrderBy(x => x.ToUpperInvariant(), StringComparer.Ordinal));
        }

        public static int ReadGptIniVersion(string text)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"(?im)^\s*Version\s*=\s*(\d+)\s*$");
            return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : 0;
        }

        /// <summary>GPT.INI text with Version= set (the line is added under [General] if missing).</summary>
        public static string SetGptIniVersion(string text, int version)
        {
            var lines = (text ?? "").Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0).ToList();
            int idx = lines.FindIndex(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\s*Version\s*=", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            if (idx >= 0) lines[idx] = "Version=" + version;
            else
            {
                int g = lines.FindIndex(l => l.Trim().Equals("[General]", StringComparison.OrdinalIgnoreCase));
                if (g < 0) { lines.Insert(0, "[General]"); g = 0; }
                lines.Insert(g + 1, "Version=" + version);
            }
            return string.Join("\r\n", lines) + "\r\n";
        }
    }
}
