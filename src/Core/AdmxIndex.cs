using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;

namespace StigGpoManager.Core
{
    /// <summary>The registry keys and values one ADMX policy writes.</summary>
    public sealed class AdmxPolicy
    {
        public string File { get; set; }
        public string Name { get; set; }
        public string DisplayName { get; set; }
        public string CategoryDisplay { get; set; }
        /// <summary>Machine, User or Both.</summary>
        public string Class { get; set; }
        /// <summary>(key, valueName); valueName null = every value under the key (list elements).</summary>
        public List<(string key, string valueName)> Footprint { get; } = new List<(string, string)>();

        public bool Covers(PolEntry e)
        {
            var vn = e.ValueName ?? "";
            foreach (var (key, valueName) in Footprint)
            {
                if (!string.Equals(key, e.Key, StringComparison.OrdinalIgnoreCase)) continue;
                if (valueName == null) return true;
                if (string.Equals(vn, valueName, StringComparison.OrdinalIgnoreCase) || string.Equals(vn, "**del." + valueName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    /// <summary>ADMX policies by display name, from the Central Store (ADML of the configured language).</summary>
    public sealed class AdmxIndex
    {
        private readonly List<AdmxPolicy> _policies = new List<AdmxPolicy>();
        public IReadOnlyList<AdmxPolicy> Policies => _policies;
        public List<string> Warnings { get; } = new List<string>();

        public static AdmxIndex Load(string storeRoot, string language)
        {
            var idx = new AdmxIndex();
            if (!Directory.Exists(storeRoot)) return idx;
            foreach (var f in Directory.GetFiles(storeRoot, "*.admx"))
            {
                try { idx.AddFile(f, Path.Combine(storeRoot, language ?? "en-US", Path.ChangeExtension(Path.GetFileName(f), ".adml"))); }
                catch (Exception ex) { idx.Warnings.Add(Path.GetFileName(f) + ": " + ex.Message); }
            }
            return idx;
        }

        public void AddFile(string admxPath, string admlPath)
        {
            var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(admlPath))
            {
                var adml = Load(admlPath);
                foreach (XmlElement s in adml.GetElementsByTagName("string")) strings[s.GetAttribute("id")] = s.InnerText;
            }
            string Resolve(string v)
            {
                if (v != null && v.StartsWith("$(string.") && v.EndsWith(")")) { var id = v.Substring(9, v.Length - 10); return strings.TryGetValue(id, out var t) ? t : id; }
                return v;
            }
            var doc = Load(admxPath);
            var cats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (XmlElement c in doc.GetElementsByTagName("category")) cats[c.GetAttribute("name")] = Resolve(c.GetAttribute("displayName"));
            foreach (XmlElement p in doc.GetElementsByTagName("policy"))
            {
                var pol = new AdmxPolicy
                {
                    File = Path.GetFileName(admxPath), Name = p.GetAttribute("name"), DisplayName = Resolve(p.GetAttribute("displayName")), Class = p.GetAttribute("class"),
                };
                var parent = p.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.LocalName == "parentCategory")?.GetAttribute("ref") ?? "";
                var local = parent.Contains(':') ? parent.Substring(parent.IndexOf(':') + 1) : parent;
                pol.CategoryDisplay = cats.TryGetValue(local, out var cd) ? cd : local;
                var key = p.GetAttribute("key");
                if (p.HasAttribute("valueName")) pol.Footprint.Add((key, p.GetAttribute("valueName")));
                foreach (XmlElement e in p.GetElementsByTagName("*"))
                {
                    if (e == p) continue;
                    var k = e.HasAttribute("key") ? e.GetAttribute("key") : key;
                    if (e.LocalName == "list") pol.Footprint.Add((k, null));
                    else if (e.HasAttribute("valueName")) pol.Footprint.Add((k, e.GetAttribute("valueName")));
                }
                if (pol.Footprint.Count == 0 && !string.IsNullOrEmpty(key)) pol.Footprint.Add((key, null));
                _policies.Add(pol);
            }
        }

        private static XmlDocument Load(string path)
        {
            var d = new XmlDocument { XmlResolver = null };
            using (var r = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) d.Load(r);
            return d;
        }

        /// <summary>
        /// The policy a report setting ("Computer|...|Policy|Windows Components/Edge/Allow X") refers to.
        /// Null when none or more than one policy fits (never a guess).
        /// </summary>
        public AdmxPolicy Find(GpoSetting s)
        {
            var display = s.DisplayName ?? "";
            var slash = display.LastIndexOf('/');
            var name = slash < 0 ? display : display.Substring(slash + 1);
            var catPath = slash < 0 ? "" : display.Substring(0, slash);
            var lastCat = catPath.Contains('/') ? catPath.Substring(catPath.LastIndexOf('/') + 1) : catPath;
            bool machine = string.Equals(s.Scope, "Computer", StringComparison.OrdinalIgnoreCase);
            var hits = _policies.Where(p => string.Equals(p.DisplayName, name, StringComparison.OrdinalIgnoreCase)
                                             && (string.Equals(p.Class, "Both", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Class, machine ? "Machine" : "User", StringComparison.OrdinalIgnoreCase))).ToList();
            if (hits.Count > 1 && lastCat.Length > 0) hits = hits.Where(p => string.Equals(p.CategoryDisplay, lastCat, StringComparison.OrdinalIgnoreCase)).ToList();
            return hits.Count == 1 ? hits[0] : null;
        }
    }
}
