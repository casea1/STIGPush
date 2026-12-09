using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace StigGpoManager.Core
{
    /// <summary>What machines end up with for one setting that both a DISA GPO and a site GPO set.</summary>
    public enum Outcome
    {
        /// <summary>The site GPO has precedence and sets a different value: the site value applies.</summary>
        SiteApplies,
        /// <summary>Both set the same value.</summary>
        SameValue,
        /// <summary>The site GPO sets it, but the DISA GPO has precedence: DISA's value applies.</summary>
        OverriddenByDisa,
        /// <summary>The site GPO wins a replacement-type setting (user right, restricted group) but lacks entries DISA requires.</summary>
        Check,
        /// <summary>Only DISA sets it (used for new or changed DISA settings).</summary>
        DisaOnly,
        /// <summary>DISA beats a Default GPO or a domain-root site GPO: intended, shown grey.</summary>
        ExpectedDisa,
        /// <summary>A Default GPO beats a DISA GPO: Default GPOs must always lose to DISA.</summary>
        DefaultWins,
    }

    public sealed class OverlapRow
    {
        public string MappingKey { get; set; }
        public string DisaGpoId { get; set; }
        public string DisaGpoName { get; set; }
        public string SiteGpoId { get; set; }
        public string SiteGpoName { get; set; }
        public string Key { get; set; }
        public string Setting { get; set; }
        public string DisaValue { get; set; }
        public string SiteValue { get; set; }
        public Outcome Outcome { get; set; }
        public string Why { get; set; }
        /// <summary>Container DNs where this row applies.</summary>
        public List<string> Targets { get; set; } = new List<string>();
        public List<string> MissingEntries { get; set; } = new List<string>();
        /// <summary>For a new DISA version: how the setting changed from the previous version (null = unchanged).</summary>
        public ChangeKind? DisaChange { get; set; }

        public string TargetsText => string.Join(", ", Targets.Select(AppConfig.FriendlyOu));
        public string MachinesGet =>
            Outcome == Outcome.SiteApplies || Outcome == Outcome.Check || Outcome == Outcome.DefaultWins ? "Site value" :
            Outcome == Outcome.SameValue ? "Same value" : "DISA value";
    }

    public sealed class SiteGpoSummary
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public List<string> LinkedOn { get; set; } = new List<string>();
        public bool Enforced { get; set; }
        public int SettingCount { get; set; }
        public int Overlaps { get; set; }
        public int Overridden { get; set; }
        public string LinkedOnText => string.Join(", ", LinkedOn.Select(AppConfig.FriendlyOu));
    }

    public sealed class DisaGpoSummary
    {
        public string MappingKey { get; set; }
        public string GpoId { get; set; }
        public string GpoName { get; set; }
        public StigVersion Version { get; set; }
        public List<string> LinkedOn { get; set; } = new List<string>();
        public int Overlaps { get; set; }
        public int Overridden { get; set; }
        public string LinkedOnText => string.Join(", ", LinkedOn.Select(AppConfig.FriendlyOu));
    }

    public sealed class SiteAnalysis
    {
        public DateTime AnalyzedUtc { get; set; }
        public List<SiteGpoSummary> SiteGpos { get; } = new List<SiteGpoSummary>();
        public List<DisaGpoSummary> DisaGpos { get; } = new List<DisaGpoSummary>();
        public List<OverlapRow> Rows { get; } = new List<OverlapRow>();
        public List<string> Warnings { get; } = new List<string>();
        /// <summary>For a STIG in use with no GPO linked on its production OUs: why (key = mapping key).</summary>
        public Dictionary<string, string> NotInProduction { get; } = new Dictionary<string, string>();
    }

    /// <summary>
    /// Parsed settings per GPO, cached on disk by GPO id and modification time so a re-scan only reads the
    /// reports of GPOs that changed (Get-GPOReport is the slow part with dozens of site GPOs).
    /// </summary>
    public sealed class SettingsCache
    {
        private readonly IGpoDirectory _dir;
        private readonly string _folder;
        private readonly Dictionary<string, List<GpoSetting>> _mem = new Dictionary<string, List<GpoSetting>>(StringComparer.OrdinalIgnoreCase);

        public SettingsCache(IGpoDirectory dir, string folder) { _dir = dir; _folder = folder; }

        public List<GpoSetting> Get(GpoInfo gpo)
        {
            var key = LinkOrdering.NormalizeGuid(gpo.Id) + "-" + gpo.ModificationTime.Ticks;
            if (_mem.TryGetValue(key, out var s)) return s;
            string xml = null;
            var file = _folder == null ? null : Path.Combine(_folder, key.Trim('{', '}').Replace("}", "") + ".xml");
            if (file != null && File.Exists(file)) { try { xml = File.ReadAllText(file, Encoding.UTF8); } catch { xml = null; } }
            if (xml == null)
            {
                xml = _dir.GetGpoReportXml(gpo.Id);
                if (file != null) { try { Directory.CreateDirectory(_folder); File.WriteAllText(file, xml, Encoding.UTF8); } catch { /* cache only */ } }
            }
            s = GpoSettingsParser.Parse(xml);
            _mem[key] = s;
            return s;
        }
    }

    /// <summary>
    /// Compares DISA GPOs with the site's own GPOs where both apply. Precedence comes from AD
    /// (Get-GPInheritance per container), so "which value do machines get" is what Group Policy will do:
    /// enforced links first, then the deepest OU, then link order.
    /// </summary>
    public static class SiteAnalyzer
    {
        public static string BaseKey(string key) { var i = (key ?? "").IndexOf('#'); return i < 0 ? key : key.Substring(0, i); }

        /// <summary>
        /// Group Policy precedence of the links that apply to one container. Each link's Order must be its link order
        /// on its own container (Target). Enforced links come first, the one nearest the domain root winning; then the
        /// rest, the deepest container first; within a container, by link order. Returned with Order = precedence.
        /// </summary>
        public static List<LinkInfo> SortByPrecedence(IEnumerable<LinkInfo> links)
        {
            int Depth(LinkInfo l) => (AppConfig.NormalizeDn(l.Target) ?? "").Split(',').Length;
            var list = links.ToList();
            var sorted = list.Where(l => l.Enforced).OrderBy(Depth).ThenBy(l => l.Order)
                .Concat(list.Where(l => !l.Enforced).OrderByDescending(Depth).ThenBy(l => l.Order))
                .Select(l => l.Clone()).ToList();
            for (int i = 0; i < sorted.Count; i++) sorted[i].Order = i + 1;
            return sorted;
        }

        public static string DomainDnOf(IGpoDirectory dir, AppConfig cfg)
        {
            try { return dir.GetDomain().DistinguishedName ?? cfg.DomainDn; } catch { return cfg.DomainDn; }
        }

        /// <summary>Every enabled link in the domain, per container (domain root, OUs, Domain Controllers).</summary>
        public static Dictionary<string, List<LinkInfo>> AllLinks(IGpoDirectory dir)
        {
            var containers = new List<string>();
            try { containers.Add(dir.GetDomain().DistinguishedName); } catch { }
            containers.AddRange(dir.GetOrganizationalUnits());
            var map = new Dictionary<string, List<LinkInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in containers.Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                List<LinkInfo> links;
                try { links = dir.GetLinks(c); } catch { continue; }
                if (links.Count > 0) map[AppConfig.NormalizeDn(c)] = links;
            }
            return map;
        }

        /// <summary>The containers to evaluate for a DISA GPO linked on <paramref name="targets"/>: those, plus every OU below them that carries a site GPO link.</summary>
        public static List<string> EvaluationContainers(IEnumerable<string> targets, Dictionary<string, List<LinkInfo>> allLinks, AppConfig cfg)
        {
            var list = new List<string>();
            foreach (var t in targets.Select(AppConfig.NormalizeDn))
            {
                if (!list.Contains(t, StringComparer.OrdinalIgnoreCase)) list.Add(t);
                foreach (var kv in allLinks)
                    if (kv.Key.Length > t.Length && kv.Key.EndsWith("," + t, StringComparison.OrdinalIgnoreCase)
                        && kv.Value.Any(l => l.Enabled && cfg.IsSiteGpo(l.GpoName)) && !list.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                        list.Add(kv.Key);
            }
            return list;
        }

        /// <summary>
        /// The inheritance list as it will be once a new DISA GPO is linked on <paramref name="linkedOn"/> the way the
        /// tool links it (below the site GPOs on that container), with the versions it replaces removed.
        /// </summary>
        public static List<LinkInfo> Simulate(List<LinkInfo> inheritance, string linkedOn, LinkInfo newLink, IEnumerable<string> removeIds, AppConfig cfg)
        {
            var remove = new HashSet<string>((removeIds ?? Enumerable.Empty<string>()).Select(LinkOrdering.NormalizeGuid), StringComparer.OrdinalIgnoreCase);
            var list = inheritance.Where(l => !remove.Contains(LinkOrdering.NormalizeGuid(l.GpoId)) && !LinkOrdering.SameGpo(l.GpoId, newLink.GpoId)).Select(l => l.Clone()).ToList();
            var t = AppConfig.NormalizeDn(linkedOn);
            int insertAt;
            // Where the tool links it (LinkOrdering.PlaceNewLink): in place of the version it replaces, else directly above
            // the first DISA GPO on that OU, else after that OU's links. Existing links are never moved.
            var replacedAt = inheritance.FindIndex(l => remove.Contains(LinkOrdering.NormalizeGuid(l.GpoId)) && !l.Enforced && AppConfig.DnEquals(l.Target, t));
            var block = Enumerable.Range(0, list.Count).Where(i => !list[i].Enforced && AppConfig.DnEquals(list[i].Target, t)).ToList();
            if (replacedAt >= 0)
                insertAt = Math.Min(inheritance.Take(replacedAt).Count(l => !remove.Contains(LinkOrdering.NormalizeGuid(l.GpoId)) && !LinkOrdering.SameGpo(l.GpoId, newLink.GpoId)), list.Count);
            else if (block.Count > 0)
            {
                var firstDisa = block.Where(i => cfg.IsDisaGpo(list[i].GpoName)).DefaultIfEmpty(-1).Min();
                insertAt = firstDisa >= 0 ? firstDisa : block.Max() + 1;
            }
            else
            {
                // No links of its own yet: it goes after the enforced links, before anything inherited from a parent.
                var ancestors = new HashSet<string>(AppConfig.AncestorDns(t), StringComparer.OrdinalIgnoreCase);
                var idx = list.FindIndex(l => !l.Enforced && ancestors.Contains(AppConfig.NormalizeDn(l.Target)));
                insertAt = idx < 0 ? list.Count : idx;
            }
            var n = newLink.Clone(); n.Target = t; n.Enabled = true;
            list.Insert(Math.Min(insertAt, list.Count), n);
            for (int i = 0; i < list.Count; i++) list[i].Order = i + 1;
            return list;
        }

        /// <summary>Rows for one DISA GPO in one container, against every site GPO that applies there.</summary>
        public static List<OverlapRow> CompareAt(string container, List<LinkInfo> inheritance, string disaGpoId, string disaName, List<GpoSetting> disaSettings,
                                                 Func<string, List<GpoSetting>> siteSettings, AppConfig cfg, string mappingKey = null, GpoKinds kinds = null)
        {
            var rows = new List<OverlapRow>();
            var disaLink = inheritance.FirstOrDefault(l => LinkOrdering.SameGpo(l.GpoId, disaGpoId));
            if (disaLink == null) return rows;
            var disaMap = new Dictionary<string, GpoSetting>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in disaSettings) disaMap[BaseKey(s.Key)] = s;
            foreach (var site in inheritance.Where(l => cfg.IsSiteGpo(l.GpoName)))
            {
                List<GpoSetting> ss;
                try { ss = siteSettings(site.GpoId); } catch { continue; }
                bool siteWins = site.Order < disaLink.Order;
                foreach (var s in ss)
                {
                    if (!disaMap.TryGetValue(BaseKey(s.Key), out var d)) continue;
                    var row = new OverlapRow
                    {
                        MappingKey = mappingKey, DisaGpoId = disaGpoId, DisaGpoName = disaName, SiteGpoId = site.GpoId, SiteGpoName = site.GpoName,
                        Key = BaseKey(s.Key), Setting = d.DisplayName, DisaValue = d.Value, SiteValue = s.Value, Targets = { AppConfig.NormalizeDn(container) },
                    };
                    bool same = SettingDiff.SameValue(d, s);
                    if (same) row.Outcome = Outcome.SameValue;
                    else if (!siteWins) row.Outcome = Outcome.OverriddenByDisa;
                    else
                    {
                        row.Outcome = Outcome.SiteApplies;
                        if (s.IsReplacementType && d.MemberIds != null && s.MemberIds != null)
                        {
                            var have = new HashSet<string>(s.MemberIds, StringComparer.OrdinalIgnoreCase);
                            for (int i = 0; i < d.MemberIds.Count; i++)
                                if (!have.Contains(d.MemberIds[i])) row.MissingEntries.Add(i < (d.MemberNames?.Count ?? 0) ? d.MemberNames[i] : d.MemberIds[i]);
                            if (row.MissingEntries.Count > 0) row.Outcome = Outcome.Check;
                        }
                    }
                    if (kinds != null)
                    {
                        var k = kinds.Of(site);
                        if (row.Outcome == Outcome.OverriddenByDisa && (k == GpoKind.Default || k == GpoKind.SiteRoot)) row.Outcome = Outcome.ExpectedDisa;
                        else if ((row.Outcome == Outcome.SiteApplies || row.Outcome == Outcome.Check) && k == GpoKind.Default) row.Outcome = Outcome.DefaultWins;
                    }
                    row.Why = Why(site, disaLink, siteWins);
                    if (row.Outcome == Outcome.ExpectedDisa) row.Why = "DISA beats " + (kinds.Of(site) == GpoKind.Default ? "the Default GPO" : "the domain-root site GPO") + ", as intended";
                    if (row.Outcome == Outcome.DefaultWins) row.Why = "Default GPOs must lose to DISA: " + row.Why;
                    rows.Add(row);
                }
            }
            return rows;
        }

        public static string Why(LinkInfo site, LinkInfo disa, bool siteWins)
        {
            string so = AppConfig.FriendlyOu(site.Target), dou = AppConfig.FriendlyOu(disa.Target);
            if (siteWins && site.Enforced) return "Site GPO link is enforced";
            if (!siteWins && disa.Enforced) return "DISA link is enforced";
            if (AppConfig.DnEquals(site.Target, disa.Target)) return siteWins ? $"above DISA on {so}" : $"DISA is above it on {so}";
            bool siteDeeper = (AppConfig.NormalizeDn(site.Target) ?? "").EndsWith("," + AppConfig.NormalizeDn(disa.Target), StringComparison.OrdinalIgnoreCase);
            if (siteDeeper) return $"{so} is below {dou}";
            return siteWins ? $"{so} link wins" : $"{dou} link beats {so} link";
        }

        /// <summary>Merges identical rows from several containers into one row listing every container.</summary>
        public static List<OverlapRow> Merge(IEnumerable<OverlapRow> rows)
        {
            var result = new List<OverlapRow>();
            foreach (var g in rows.GroupBy(r => (LinkOrdering.NormalizeGuid(r.DisaGpoId), LinkOrdering.NormalizeGuid(r.SiteGpoId ?? ""), r.Key, r.Outcome, r.Why)))
            {
                var first = g.First();
                foreach (var t in g.Skip(1).SelectMany(r => r.Targets))
                    if (!first.Targets.Contains(t, StringComparer.OrdinalIgnoreCase)) first.Targets.Add(t);
                result.Add(first);
            }
            return result;
        }

        /// <summary>The DISA GPO in production for a mapping: the newest version with an enabled link on one of its production OUs.</summary>
        public static (GpoInfo gpo, StigVersion version, List<string> linkedOn) ProductionGpo(GpoMapping m, List<GpoInfo> all, Dictionary<string, List<LinkInfo>> allLinks)
        {
            var family = all.Select(g => (g, v: m.VersionOfName(g.DisplayName))).Where(x => x.v != null).OrderByDescending(x => x.v).ToList();
            foreach (var (g, v) in family)
            {
                var on = m.ProdTargets.Select(AppConfig.NormalizeDn)
                    .Where(t => allLinks.TryGetValue(t, out var ls) && ls.Any(l => l.Enabled && LinkOrdering.SameGpo(l.GpoId, g.Id))).ToList();
                if (on.Count > 0) return (g, v, on);
            }
            return (null, null, new List<string>());
        }

        /// <summary>
        /// Why a STIG in use has no GPO linked on its production OUs: no GPO matches its name, it is linked elsewhere
        /// (named), its links there are off, or it is linked only on its pilot OUs.
        /// </summary>
        public static string WhyNotInProduction(GpoMapping m, List<GpoInfo> all, Dictionary<string, List<LinkInfo>> allLinks)
        {
            var family = all.Where(g => m.VersionOfName(g.DisplayName) != null).OrderByDescending(g => m.VersionOfName(g.DisplayName)).ToList();
            if (family.Count == 0)
                return $"no GPO named like \"{m.NameTemplate}\" (check the name in Settings)";
            var newest = family[0];
            var where = allLinks.Where(kv => kv.Value.Any(l => family.Any(g => LinkOrdering.SameGpo(g.Id, l.GpoId)))).ToList();
            if (where.Count == 0) return $"{newest.DisplayName} is not linked anywhere";
            var enabled = where.Where(kv => kv.Value.Any(l => l.Enabled && family.Any(g => LinkOrdering.SameGpo(g.Id, l.GpoId)))).Select(kv => kv.Key).ToList();
            if (enabled.Count == 0) return "linked on " + string.Join(", ", where.Select(kv => AppConfig.FriendlyOu(kv.Key))) + " with the link off";
            var pilot = enabled.Where(c => m.PilotTargets.Any(t => AppConfig.DnEquals(t, c))).ToList();
            var other = enabled.Except(pilot, StringComparer.OrdinalIgnoreCase).ToList();
            if (other.Count == 0) return "pilot only: " + string.Join(", ", pilot.Select(AppConfig.FriendlyOu));
            return "linked on " + string.Join(", ", other.Select(AppConfig.FriendlyOu)) + ", which is not one of its production OUs (Settings)";
        }

        /// <summary>Current production: every managed DISA GPO against every site GPO, where both apply.</summary>
        public static SiteAnalysis AnalyzeCurrent(AppConfig cfg, IGpoDirectory dir, SettingsCache cache, Action<string> progress = null)
        {
            var result = new SiteAnalysis { AnalyzedUtc = DateTime.UtcNow };
            progress?.Invoke("Reading GPO links ...");
            var all = dir.GetAllGpos();
            var byId = all.GroupBy(g => LinkOrdering.NormalizeGuid(g.Id)).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var allLinks = AllLinks(dir);
            var kinds = new GpoKinds(cfg, all, DomainDnOf(dir, cfg));

            // Site GPOs: every non-DISA GPO with an enabled link anywhere.
            var sites = new Dictionary<string, SiteGpoSummary>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in allLinks)
                foreach (var l in kv.Value.Where(l => l.Enabled && cfg.IsSiteGpo(l.GpoName)))
                {
                    var id = LinkOrdering.NormalizeGuid(l.GpoId);
                    if (!sites.TryGetValue(id, out var s)) sites[id] = s = new SiteGpoSummary { Id = id, Name = l.GpoName };
                    if (!s.LinkedOn.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) s.LinkedOn.Add(kv.Key);
                    s.Enforced |= l.Enforced;
                }
            List<GpoSetting> SettingsOf(string id) => byId.TryGetValue(LinkOrdering.NormalizeGuid(id), out var g) ? cache.Get(g) : new List<GpoSetting>();
            foreach (var s in sites.Values)
            {
                progress?.Invoke("Reading " + s.Name + " ...");
                try { s.SettingCount = SettingsOf(s.Id).Count; } catch (Exception ex) { result.Warnings.Add($"{s.Name}: {ex.Message}"); }
            }

            var inheritanceCache = new Dictionary<string, List<LinkInfo>>(StringComparer.OrdinalIgnoreCase);
            List<LinkInfo> Inh(string c)
            {
                if (!inheritanceCache.TryGetValue(c, out var l)) inheritanceCache[c] = l = dir.GetInheritance(c);
                return l;
            }

            foreach (var m in cfg.Mappings)
            {
                var (gpo, version, on) = ProductionGpo(m, all, allLinks);
                if (gpo == null) { result.NotInProduction[m.Key] = WhyNotInProduction(m, all, allLinks); continue; }
                progress?.Invoke("Comparing " + gpo.DisplayName + " ...");
                var summary = new DisaGpoSummary { MappingKey = m.Key, GpoId = gpo.Id, GpoName = gpo.DisplayName, Version = version, LinkedOn = on };
                var disaSettings = cache.Get(gpo);
                var rows = new List<OverlapRow>();
                foreach (var c in EvaluationContainers(on, allLinks, cfg))
                {
                    try { rows.AddRange(CompareAt(c, Inh(c), gpo.Id, gpo.DisplayName, disaSettings, SettingsOf, cfg, m.Key, kinds)); }
                    catch (Exception ex) { result.Warnings.Add($"{AppConfig.FriendlyOu(c)}: {ex.Message}"); }
                }
                rows = Merge(rows);
                summary.Overlaps = rows.Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                summary.Overridden = rows.Where(r => r.Outcome == Outcome.OverriddenByDisa || r.Outcome == Outcome.DefaultWins).Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                result.DisaGpos.Add(summary);
                result.Rows.AddRange(rows);
            }
            foreach (var s in sites.Values)
            {
                var mine = result.Rows.Where(r => LinkOrdering.SameGpo(r.SiteGpoId, s.Id)).ToList();
                s.Overlaps = mine.Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                s.Overridden = mine.Where(r => r.Outcome == Outcome.OverriddenByDisa || r.Outcome == Outcome.DefaultWins).Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                result.SiteGpos.Add(s);
            }
            result.SiteGpos.Sort((a, b) => b.Overridden != a.Overridden ? b.Overridden.CompareTo(a.Overridden) : b.Overlaps != a.Overlaps ? b.Overlaps.CompareTo(a.Overlaps) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        /// <summary>
        /// A DISA GPO that is imported but not linked yet, as it will be once linked on <paramref name="targets"/>
        /// (replacing <paramref name="replaceIds"/>). Includes rows for DISA-only settings that change compared with
        /// <paramref name="previousSettings"/> (all of them for a new STIG).
        /// </summary>
        public static List<OverlapRow> AnalyzeCandidate(AppConfig cfg, IGpoDirectory dir, SettingsCache cache, string mappingKey, GpoInfo newGpo,
                                                        IEnumerable<string> targets, IEnumerable<string> replaceIds, List<GpoSetting> previousSettings)
        {
            var all = dir.GetAllGpos();
            var byId = all.GroupBy(g => LinkOrdering.NormalizeGuid(g.Id)).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            List<GpoSetting> SettingsOf(string id) => byId.TryGetValue(LinkOrdering.NormalizeGuid(id), out var g) ? cache.Get(g) : new List<GpoSetting>();
            var allLinks = AllLinks(dir);
            var kinds = new GpoKinds(cfg, all, DomainDnOf(dir, cfg));
            var newSettings = cache.Get(newGpo);
            var replace = (replaceIds ?? Enumerable.Empty<string>()).ToList();
            var rows = new List<OverlapRow>();
            var link = new LinkInfo { GpoId = newGpo.Id, GpoName = newGpo.DisplayName, Enabled = true };
            foreach (var t in targets.Select(AppConfig.NormalizeDn).Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (var c in EvaluationContainers(new[] { t }, allLinks, cfg))
                {
                    List<LinkInfo> inh;
                    try { inh = dir.GetInheritance(c); } catch { continue; }
                    var sim = Simulate(inh, t, link, replace, cfg);
                    rows.AddRange(CompareAt(c, sim, newGpo.Id, newGpo.DisplayName, newSettings, SettingsOf, cfg, mappingKey, kinds));
                }
            rows = Merge(rows);

            // How each setting changed from the previous version; changes no site GPO sets are DISA-only rows.
            var changes = SettingDiff.Compare(previousSettings ?? new List<GpoSetting>(), newSettings)
                .GroupBy(c => BaseKey(c.Key), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows) if (changes.TryGetValue(r.Key, out var ch)) r.DisaChange = ch.Kind;
            var covered = new HashSet<string>(rows.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
            foreach (var ch in changes.Values.Where(c => !covered.Contains(BaseKey(c.Key))))
                rows.Add(new OverlapRow
                {
                    MappingKey = mappingKey, DisaGpoId = newGpo.Id, DisaGpoName = newGpo.DisplayName, Key = BaseKey(ch.Key), Setting = ch.DisplayName,
                    DisaValue = ch.NewValue ?? "(removed)", SiteValue = ch.OldValue, Outcome = Outcome.DisaOnly, DisaChange = ch.Kind,
                    Why = ch.Kind == ChangeKind.Added ? (previousSettings == null || previousSettings.Count == 0 ? "only DISA sets it" : "new in this version · only DISA sets it")
                        : ch.Kind == ChangeKind.Removed ? "DISA no longer sets it" : "changed in this version · only DISA sets it",
                    Targets = targets.Select(AppConfig.NormalizeDn).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                });
            return rows;
        }
    }
}
