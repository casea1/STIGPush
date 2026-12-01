using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml;

namespace StigGpoManager.Core
{
    /// <summary>One template in the Central Store, with where it came from.</summary>
    public sealed class StoreTemplate
    {
        public string Name { get; set; }
        public string Revision { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public string Source { get; set; }
        /// <summary>DISA, Custom or Windows/other.</summary>
        public string Category { get; set; }
        public bool HasAdml { get; set; }
        public string State => HasAdml ? "OK" : "ADML missing";
    }

    /// <summary>templates.json in the working folder: which package or zip put each file into the store.</summary>
    public sealed class TemplateManifest
    {
        public sealed class Entry { public string Source; public string Category; public DateTime AddedUtc; public string Sha256; }
        public Dictionary<string, Entry> Files { get; } = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        public string Path { get; private set; }

        public static TemplateManifest Load(string path)
        {
            var m = new TemplateManifest { Path = path };
            if (!File.Exists(path)) return m;
            try
            {
                var o = Json.AsObject(Json.Parse(File.ReadAllText(path)));
                foreach (var kv in o ?? Json.NewObject())
                {
                    var e = Json.AsObject(kv.Value);
                    if (e == null) continue;
                    DateTime.TryParse(Json.GetString(e, "addedUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t);
                    m.Files[kv.Key] = new Entry { Source = Json.GetString(e, "source"), Category = Json.GetString(e, "category"), AddedUtc = t, Sha256 = Json.GetString(e, "sha256") };
                }
            }
            catch (FormatException) { /* a damaged manifest only loses the Source column */ }
            return m;
        }

        public void Record(string relativeTarget, string source, string category, string sha256) =>
            Files[relativeTarget] = new Entry { Source = source, Category = category, AddedUtc = DateTime.UtcNow, Sha256 = sha256 };

        public void Save()
        {
            var o = Json.NewObject();
            foreach (var kv in Files.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var e = Json.NewObject();
                e["source"] = kv.Value.Source; e["category"] = kv.Value.Category; e["addedUtc"] = kv.Value.AddedUtc.ToString("o"); e["sha256"] = kv.Value.Sha256;
                o[kv.Key] = e;
            }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
            var tmp = Path + ".tmp";
            File.WriteAllText(tmp, Json.Serialize(o, indent: true));
            if (File.Exists(Path)) File.Replace(tmp, Path, null); else File.Move(tmp, Path);
        }
    }

    public static class TemplateStore
    {
        /// <summary>The revision attribute of an ADMX/ADML root element ("1.0"); null if missing or unreadable.</summary>
        public static string ReadRevision(string path)
        {
            try
            {
                using (var r = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                {
                    while (r.Read()) if (r.NodeType == XmlNodeType.Element) return r.GetAttribute("revision");
                }
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>-1, 0, 1 comparing "1.2" with "1.10" numerically; null when either cannot be read.</summary>
        public static int? CompareRevisions(string a, string b)
        {
            if (!Version.TryParse(Pad(a), out var va) || !Version.TryParse(Pad(b), out var vb)) return null;
            return va.CompareTo(vb);
        }

        private static string Pad(string s) => s == null ? null : (s.Contains('.') ? s : s + ".0");

        public static List<StoreTemplate> List(string storeRoot, string language, TemplateManifest manifest)
        {
            var list = new List<StoreTemplate>();
            if (!Directory.Exists(storeRoot)) return list;
            var langDir = System.IO.Path.Combine(storeRoot, language ?? "en-US");
            foreach (var f in Directory.GetFiles(storeRoot, "*.admx").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var name = System.IO.Path.GetFileName(f);
                manifest.Files.TryGetValue(name, out var e);
                list.Add(new StoreTemplate
                {
                    Name = name, Revision = ReadRevision(f), LastWriteUtc = File.GetLastWriteTimeUtc(f),
                    HasAdml = File.Exists(System.IO.Path.Combine(langDir, System.IO.Path.ChangeExtension(name, ".adml"))),
                    Source = e?.Source ?? "Already in store", Category = e?.Category ?? "Windows/other",
                });
            }
            return list;
        }

        /// <summary>Templates in a zip or folder of custom ADMX/ADML (e.g. in-house tools). A zip is extracted under <paramref name="workFolder"/>.</summary>
        public static List<TemplateFile> FromZipOrFolder(string path, string language, string workFolder, List<string> warnings)
        {
            var root = path;
            if (File.Exists(path))
            {
                root = System.IO.Path.Combine(workFolder, "templates-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                Directory.CreateDirectory(root);
                using (var zip = ZipFile.OpenRead(path))
                    foreach (var en in zip.Entries.Where(e => e.Name.EndsWith(".admx", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".adml", StringComparison.OrdinalIgnoreCase)))
                    {
                        var dest = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, en.FullName));
                        if (!dest.StartsWith(System.IO.Path.GetFullPath(root) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest));
                        en.ExtractToFile(dest, true);
                        File.SetLastWriteTimeUtc(dest, en.LastWriteTime.UtcDateTime);
                    }
            }
            else if (!Directory.Exists(path)) throw new FileNotFoundException("Not found: " + path);
            var t = PackageScanner.FindTemplates(root, language, warnings);
            foreach (var adml in t.Where(x => x.Kind == TemplateKind.Adml))
                if (!t.Any(x => x.Kind == TemplateKind.Admx && string.Equals(System.IO.Path.GetFileNameWithoutExtension(x.FileName), System.IO.Path.GetFileNameWithoutExtension(adml.FileName), StringComparison.OrdinalIgnoreCase))
                    && warnings != null)
                    warnings.Add(adml.FileName + " has no matching ADMX in this zip.");
            foreach (var admx in t.Where(x => x.Kind == TemplateKind.Admx))
                if (!t.Any(x => x.Kind == TemplateKind.Adml && string.Equals(System.IO.Path.GetFileNameWithoutExtension(x.FileName), System.IO.Path.GetFileNameWithoutExtension(admx.FileName), StringComparison.OrdinalIgnoreCase))
                    && warnings != null)
                    warnings.Add(admx.FileName + $" has no {language} ADML in this zip.");
            return t;
        }
    }
}
