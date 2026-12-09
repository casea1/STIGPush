using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace StigGpoManager.Core
{
    /// <summary>What a linked GPO is, for deciding whether its winning or losing a setting is expected.</summary>
    public enum GpoKind
    {
        /// <summary>A DISA STIG GPO (DisaGpoPrefix or a version of a STIG in use).</summary>
        Disa,
        /// <summary>Default Domain Policy / Default Domain Controllers Policy: must always lose to the DISA GPOs.</summary>
        Default,
        /// <summary>A site GPO whose comment starts with the exception tag (EXCEPTION:). The only GPOs that may be Enforced.</summary>
        Exception,
        /// <summary>A site GPO, this link at the domain root (domain-wide baseline).</summary>
        SiteRoot,
        /// <summary>A site GPO, this link on an OU (a targeted, planned override).</summary>
        SiteOu,
    }

    public enum ConflictType
    {
        /// <summary>A DISA GPO beats a Default GPO or a domain-root site GPO. Expected (grey).</summary>
        ExpectedDisaWins,
        /// <summary>A site GPO on an OU beats a domain-root site GPO. Expected (grey).</summary>
        ExpectedOuWins,
        /// <summary>An exception GPO beats a DISA GPO: an approved deviation (needs an ISSM exception / POA&amp;M for the SCAP checks).</summary>
        ApprovedDeviation,
        /// <summary>A site GPO beats another GPO in a way that needs no action.</summary>
        SiteOverride,
        /// <summary>An untagged site GPO replaces a DISA user right, audit setting or security option.</summary>
        Undocumented,
        /// <summary>An exception or OU site GPO loses to a DISA GPO, or a Default GPO beats a DISA GPO.</summary>
        Problem,
    }

    public sealed class ConflictSide
    {
        public string GpoId { get; set; }
        public string GpoName { get; set; }
        public GpoKind Kind { get; set; }
        public string Value { get; set; }
        public string LinkedOn { get; set; }
        public bool Enforced { get; set; }
        public string Text => $"{GpoName} = {Value}";
    }

    public sealed class Conflict
    {
        public string Key { get; set; }
        public string Setting { get; set; }
        public string Category { get; set; }
        public ConflictSide Winner { get; set; }
        public ConflictSide Loser { get; set; }
        public ConflictType Type { get; set; }
        /// <summary>Containers where this winner beats this loser.</summary>
        public List<string> Containers { get; set; } = new List<string>();
        public string Note { get; set; }
        /// <summary>For problems: what to do, in this order: link order, a site GPO on that OU, an exception GPO with a CCB record. Never Enforced.</summary>
        public List<string> Fixes { get; set; } = new List<string>();
        /// <summary>The winning value is weaker than the losing one (against DISA: any departure from DISA's value).</summary>
        public bool Weaker { get; set; }
        public bool SecurityCategory { get; set; }
        public string ContainersText => string.Join(", ", Containers.Select(AppConfig.FriendlyOu));
    }

    public sealed class EnforcedLinkRow
    {
        public string Container { get; set; }
        public string GpoId { get; set; }
        public string GpoName { get; set; }
        public GpoKind Kind { get; set; }
        public bool Approved { get; set; }
        public string Note { get; set; }
    }

    public sealed class LinkOrderIssue
    {
        public string Container { get; set; }
        public string GpoName { get; set; }
        public GpoKind Kind { get; set; }
        public int Order { get; set; }
        public string AboveIt { get; set; }
        public string Note { get; set; }
    }

    public sealed class ConflictReport
    {
        public DateTime AnalyzedUtc { get; set; }
        public List<Conflict> Conflicts { get; } = new List<Conflict>();
        public List<EnforcedLinkRow> EnforcedLinks { get; } = new List<EnforcedLinkRow>();
        public List<LinkOrderIssue> LinkOrder { get; } = new List<LinkOrderIssue>();
        public List<string> TagIssues { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
    }

    /// <summary>One setting whose winner would change if a link were Enforced.</summary>
    public sealed class EnforceFlip
    {
        public string Container { get; set; }
        public string Setting { get; set; }
        public string Category { get; set; }
        public ConflictSide Loser { get; set; }
        public string NewValue { get; set; }
        public bool LoserIsDisa { get; set; }
        public bool LoserIsOuSite { get; set; }
        public bool Weaker { get; set; }
        public bool SecurityCategory { get; set; }
        /// <summary>The GPO being enforced is a tagged exception: a weaker value is an approved deviation.</summary>
        public bool ApprovedDeviation { get; set; }
    }

    /// <summary>Kind of every GPO, from its name, id, comment and where the link is.</summary>
    public sealed class GpoKinds
    {
        public const string DefaultDomainPolicyId = "{31B2F340-016D-11D2-945F-00C04FB984F9}";
        public const string DefaultDcPolicyId = "{6AC1786C-016F-11D2-945F-00C04FB984F9}";
        private readonly AppConfig _cfg;
        private readonly Dictionary<string, GpoInfo> _byId;
        private readonly string _root;

        public GpoKinds(AppConfig cfg, IEnumerable<GpoInfo> gpos, string domainDn)
        {
            _cfg = cfg;
            _byId = gpos.GroupBy(g => LinkOrdering.NormalizeGuid(g.Id)).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            _root = AppConfig.NormalizeDn(domainDn);
        }

        public GpoInfo Gpo(string id) => _byId.TryGetValue(LinkOrdering.NormalizeGuid(id) ?? "", out var g) ? g : null;

        public static bool IsDefault(string id, string name) =>
            LinkOrdering.SameGpo(id, DefaultDomainPolicyId) || LinkOrdering.SameGpo(id, DefaultDcPolicyId) ||
            string.Equals(name, "Default Domain Policy", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "Default Domain Controllers Policy", StringComparison.OrdinalIgnoreCase);

        public bool IsException(string id) => _cfg.HasExceptionTag(Gpo(id)?.Description);

        public GpoKind Of(string id, string name, string linkedOn)
        {
            if (_cfg.IsDisaGpo(name)) return GpoKind.Disa;
            if (IsDefault(id, name)) return GpoKind.Default;
            if (IsException(id)) return GpoKind.Exception;
            return linkedOn != null && AppConfig.DnEquals(linkedOn, _root) ? GpoKind.SiteRoot : GpoKind.SiteOu;
        }

        public GpoKind Of(LinkInfo l, string container = null) => Of(l.GpoId, l.GpoName, l.Target ?? container);

        public static string Label(GpoKind k) =>
            k == GpoKind.Disa ? "DISA" : k == GpoKind.Default ? "Default" : k == GpoKind.Exception ? "exception" : k == GpoKind.SiteRoot ? "site (domain root)" : "site (OU)";
    }

    public static class ConflictAnalyzer
    {
        private static readonly HashSet<string> SecurityCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "UserRightsAssignment", "SecurityOptions", "Audit", "AuditSetting", "RestrictedGroups",
        };

        public static bool IsSecurityCategory(GpoSetting s) => s != null && SecurityCategories.Contains(s.Category ?? "");

        public static ConflictReport Analyze(AppConfig cfg, IGpoDirectory dir, SettingsCache cache, Action<string> progress = null)
        {
            var report = new ConflictReport { AnalyzedUtc = DateTime.UtcNow };
            progress?.Invoke("Reading GPOs and links ...");
            var all = dir.GetAllGpos();
            var domainDn = cfg.DomainDn;
            try { domainDn = dir.GetDomain().DistinguishedName ?? domainDn; } catch { }
            var kinds = new GpoKinds(cfg, all, domainDn);
            var allLinks = SiteAnalyzer.AllLinks(dir);
            var settingsById = new Dictionary<string, Dictionary<string, GpoSetting>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, GpoSetting> SettingsOf(string id)
            {
                var key = LinkOrdering.NormalizeGuid(id);
                if (settingsById.TryGetValue(key, out var m)) return m;
                m = new Dictionary<string, GpoSetting>(StringComparer.OrdinalIgnoreCase);
                var g = kinds.Gpo(id);
                if (g != null)
                {
                    try { foreach (var s in cache.Get(g)) m[SiteAnalyzer.BaseKey(s.Key)] = s; }
                    catch (Exception ex) { report.Warnings.Add($"{g.DisplayName}: {ex.Message}"); }
                }
                settingsById[key] = m;
                return m;
            }

            // ---- every setting two GPOs set differently, in every container with links
            var merged = new Dictionary<string, Conflict>(StringComparer.OrdinalIgnoreCase);
            foreach (var container in allLinks.Keys)
            {
                progress?.Invoke("Comparing GPOs on " + AppConfig.FriendlyOu(container) + " ...");
                List<LinkInfo> inh;
                try { inh = dir.GetInheritance(container); }
                catch (Exception ex) { report.Warnings.Add($"{AppConfig.FriendlyOu(container)}: {ex.Message}"); continue; }
                var setters = new Dictionary<string, List<(LinkInfo link, GpoSetting s)>>(StringComparer.OrdinalIgnoreCase);
                foreach (var l in inh)
                    foreach (var kv in SettingsOf(l.GpoId))
                    {
                        if (!setters.TryGetValue(kv.Key, out var list)) setters[kv.Key] = list = new List<(LinkInfo, GpoSetting)>();
                        if (!list.Any(x => LinkOrdering.SameGpo(x.link.GpoId, l.GpoId))) list.Add((l, kv.Value));
                    }
                foreach (var kv in setters.Where(x => x.Value.Count > 1))
                {
                    var (w, ws) = kv.Value[0];
                    foreach (var (l, ls) in kv.Value.Skip(1))
                    {
                        if (SettingDiff.SameValue(ws, ls)) continue;
                        var id = LinkOrdering.NormalizeGuid(w.GpoId) + "|" + LinkOrdering.NormalizeGuid(l.GpoId) + "|" + kv.Key;
                        if (merged.TryGetValue(id, out var existing)) { if (!existing.Containers.Contains(container, StringComparer.OrdinalIgnoreCase)) existing.Containers.Add(container); continue; }
                        var c = new Conflict
                        {
                            Key = kv.Key, Setting = ls.DisplayName ?? ws.DisplayName, Category = ws.Category, Containers = { container },
                            Winner = Side(w, ws, kinds), Loser = Side(l, ls, kinds), SecurityCategory = IsSecurityCategory(ws) || IsSecurityCategory(ls),
                        };
                        c.Weaker = IsWeaker(ws, ls, c.Loser.Kind == GpoKind.Disa);
                        Classify(c, ws, ls);
                        merged[id] = c;
                    }
                }
            }
            report.Conflicts.AddRange(merged.Values.OrderBy(c => Rank(c.Type)).ThenBy(c => c.Setting, StringComparer.OrdinalIgnoreCase));

            // ---- Enforced links
            foreach (var kv in allLinks)
                foreach (var l in kv.Value.Where(x => x.Enforced))
                {
                    var k = kinds.Of(l, kv.Key);
                    var row = new EnforcedLinkRow { Container = kv.Key, GpoId = l.GpoId, GpoName = l.GpoName, Kind = k, Approved = k == GpoKind.Exception && l.Enabled };
                    row.Note = k == GpoKind.Exception ? (l.Enabled ? "approved exception" : "approved exception (link disabled)")
                             : k == GpoKind.Default ? "Default GPOs must never be Enforced: they must lose to the DISA GPOs"
                             : k == GpoKind.Disa ? "DISA link is Enforced: it overrides site GPOs and exceptions on every OU below"
                             : $"not an approved exception: its comment does not start with {cfg.ExceptionTag}";
                    report.EnforcedLinks.Add(row);
                }

            // ---- link order on each container: exceptions, site GPOs, DISA, Defaults last
            foreach (var kv in allLinks)
            {
                var seq = kv.Value.Where(l => l.Enabled).OrderBy(l => l.Order).ToList();
                for (int i = 0; i < seq.Count; i++)
                {
                    var k = kinds.Of(seq[i], kv.Key);
                    var above = seq.Take(i).FirstOrDefault(x => OrderRank(kinds.Of(x, kv.Key)) > OrderRank(k));
                    if (above == null) continue;
                    var ak = kinds.Of(above, kv.Key);
                    report.LinkOrder.Add(new LinkOrderIssue
                    {
                        Container = kv.Key, GpoName = seq[i].GpoName, Kind = k, Order = seq[i].Order, AboveIt = above.GpoName,
                        Note = $"{GpoKinds.Label(k)} GPO at order {seq[i].Order} is below {GpoKinds.Label(ak)} GPO '{above.GpoName}' (order {above.Order}). " +
                               "Expected order: exception GPOs, site GPOs, DISA GPOs, Default GPOs last.",
                    });
                }
            }

            // ---- exception tags
            foreach (var name in cfg.ExceptionGpos ?? new List<string>())
            {
                var g = all.FirstOrDefault(x => string.Equals(x.DisplayName, name, StringComparison.OrdinalIgnoreCase));
                if (g == null) report.TagIssues.Add($"'{name}' is listed as an exception GPO but does not exist.");
                else if (!cfg.HasExceptionTag(g.Description))
                    report.TagIssues.Add($"'{name}' is listed as an exception GPO but its comment does not start with {cfg.ExceptionTag}" +
                                         (string.IsNullOrWhiteSpace(g.Description) ? " (no comment)." : $" (comment: \"{Short(g.Description)}\")."));
            }
            return report;
        }

        private static string Short(string s) => s.Length > 60 ? s.Substring(0, 57) + "..." : s;

        private static ConflictSide Side(LinkInfo l, GpoSetting s, GpoKinds kinds) => new ConflictSide
        {
            GpoId = l.GpoId, GpoName = l.GpoName, Kind = kinds.Of(l), Value = s.Value, LinkedOn = l.Target, Enforced = l.Enforced,
        };

        public static int Rank(ConflictType t) =>
            t == ConflictType.Problem ? 0 : t == ConflictType.Undocumented ? 1 : t == ConflictType.ApprovedDeviation ? 2 : t == ConflictType.SiteOverride ? 3 : t == ConflictType.ExpectedOuWins ? 4 : 5;

        private static int OrderRank(GpoKind k) => k == GpoKind.Exception ? 0 : k == GpoKind.Disa ? 2 : k == GpoKind.Default ? 3 : 1;

        public static void Classify(Conflict c, GpoSetting winning, GpoSetting losing)
        {
            var w = c.Winner; var l = c.Loser;
            var at = AppConfig.FriendlyOu(c.Containers.FirstOrDefault());
            switch (w.Kind)
            {
                case GpoKind.Disa:
                    if (l.Kind == GpoKind.Default || l.Kind == GpoKind.SiteRoot || l.Kind == GpoKind.Disa)
                    { c.Type = ConflictType.ExpectedDisaWins; c.Note = $"{w.GpoName} beats {l.GpoName}, as intended."; }
                    else
                    {
                        c.Type = ConflictType.Problem;
                        c.Note = l.Kind == GpoKind.Exception ? $"Exception GPO {l.GpoName} loses to {w.GpoName}." : $"{l.GpoName} (on an OU, meant to correct DISA) loses to {w.GpoName}.";
                        c.Fixes.AddRange(FixesFor(c, at));
                    }
                    break;
                case GpoKind.Default:
                    if (l.Kind == GpoKind.Disa)
                    {
                        c.Type = ConflictType.Problem;
                        c.Note = $"{w.GpoName} beats {l.GpoName}; Default GPOs must always lose to the DISA GPOs.";
                        c.Fixes.Add(SameContainer(w, l)
                            ? $"Change the link order on {AppConfig.FriendlyOu(w.LinkedOn)}: move {w.GpoName} below {l.GpoName} (Default GPOs last)."
                            : $"Remove the Enforced flag from {w.GpoName}, or link {l.GpoName} where {w.GpoName} is linked, above it.");
                    }
                    else { c.Type = ConflictType.SiteOverride; c.Note = $"{w.GpoName} beats {l.GpoName}; Default GPOs belong last on each OU."; }
                    break;
                case GpoKind.Exception:
                    c.Type = l.Kind == GpoKind.Disa ? ConflictType.ApprovedDeviation : ConflictType.SiteOverride;
                    c.Note = l.Kind == GpoKind.Disa
                        ? $"Approved deviation ({w.GpoName}). The matching SCAP checks need an ISSM exception or POA&M."
                        : $"Exception {w.GpoName} beats {l.GpoName}.";
                    break;
                default: // site GPO, root or OU
                    if (w.Kind == GpoKind.SiteOu && l.Kind == GpoKind.SiteRoot)
                    { c.Type = ConflictType.ExpectedOuWins; c.Note = $"{w.GpoName} (on {AppConfig.FriendlyOu(w.LinkedOn)}) beats {l.GpoName} (domain root), as intended."; }
                    else if (l.Kind == GpoKind.Disa && c.SecurityCategory && c.Weaker)
                    {
                        c.Type = ConflictType.Undocumented;
                        c.Note = $"{w.GpoName} replaces DISA's {CategoryName(c.Category)} with a weaker value, without the exception tag. Tag it EXCEPTION: with a CCB record, or move the setting.";
                    }
                    else { c.Type = ConflictType.SiteOverride; c.Note = l.Kind == GpoKind.Disa ? $"{w.GpoName} overrides DISA here (planned site setting)." : $"{w.GpoName} beats {l.GpoName}."; }
                    break;
            }
            if (w.Enforced && w.Kind != GpoKind.Exception)
            {
                c.Note += $" It wins through an Enforced link that is not an approved exception.";
                if (c.Type != ConflictType.Problem && l.Kind == GpoKind.Disa) c.Type = ConflictType.Undocumented;
            }
        }

        private static bool SameContainer(ConflictSide a, ConflictSide b) => a.LinkedOn != null && AppConfig.DnEquals(a.LinkedOn, b.LinkedOn);

        private static IEnumerable<string> FixesFor(Conflict c, string at)
        {
            var w = c.Winner; var l = c.Loser;
            if (SameContainer(w, l))
                yield return $"1. Link order: on {AppConfig.FriendlyOu(w.LinkedOn)}, move {l.GpoName} above {w.GpoName}.";
            else
                yield return $"1. Link order: link {l.GpoName} on {AppConfig.FriendlyOu(w.LinkedOn)}, above {w.GpoName}.";
            yield return $"2. Move the setting into a site GPO linked on {AppConfig.FriendlyOu(w.LinkedOn)} above {w.GpoName}.";
            if (l.Kind != GpoKind.Exception)
                yield return $"3. Make {l.GpoName} an exception GPO: comment starting EXCEPTION: with its CCB record.";
            else
                yield return "3. Record it with the CCB and keep the exception tag; never edit the DISA GPO.";
        }

        public static string CategoryName(string category)
        {
            switch ((category ?? "").ToLowerInvariant())
            {
                case "userrightsassignment": return "user rights list";
                case "securityoptions": return "security option";
                case "audit": case "auditsetting": return "audit setting";
                case "restrictedgroups": return "restricted group";
                default: return "setting";
            }
        }

        // ---------------------------------------------------------------- weaker values

        /// <summary>
        /// Whether <paramref name="candidate"/> is weaker than <paramref name="current"/>. Against a DISA value any
        /// difference counts (it departs from the STIG). Otherwise: a replacement list missing entries, or a number
        /// moving the wrong way for its kind (shorter password, longer password age, more failed attempts allowed).
        /// </summary>
        public static bool IsWeaker(GpoSetting candidate, GpoSetting current, bool currentIsDisa)
        {
            if (candidate == null || current == null) return false;
            if (SettingDiff.SameValue(candidate, current)) return false;
            if (current.MemberIds != null && candidate.MemberIds != null)
            {
                // For "deny" rights a shorter list is weaker; for grant rights a longer list is.
                bool deny = (current.Key ?? "").IndexOf("Deny", StringComparison.OrdinalIgnoreCase) >= 0;
                var cur = new HashSet<string>(current.MemberIds, StringComparer.OrdinalIgnoreCase);
                var cand = new HashSet<string>(candidate.MemberIds, StringComparer.OrdinalIgnoreCase);
                return deny ? !cur.IsSubsetOf(cand) : !cand.IsSubsetOf(cur);
            }
            if (currentIsDisa) return true;
            var a = Numbers(current); var b = Numbers(candidate);
            foreach (var kv in b)
            {
                if (!a.TryGetValue(kv.Key, out var old)) continue;
                var dir = Direction(kv.Key);
                if (dir > 0 && kv.Value < old) return true;
                if (dir < 0 && (kv.Value > old || (kv.Value == 0 && old > 0 && ZeroMeansNever(kv.Key)))) return true;
            }
            return false;
        }

        /// <summary>Numbers in a setting: "PasswordLength=14; PasswordAgeDays=30" by name; an account policy's
        /// "SettingNumber=14" under the policy's own name (the last part of its key).</summary>
        private static Dictionary<string, double> Numbers(GpoSetting s)
        {
            var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var policy = SiteAnalyzer.BaseKey(s.Key ?? "");
            policy = policy.Substring(Math.Max(policy.LastIndexOf('/'), policy.LastIndexOf('|')) + 1);
            foreach (Match m in Regex.Matches(s.Value ?? "", @"([A-Za-z][A-Za-z0-9 ]*?)\s*=\s*(-?\d+(?:\.\d+)?)\b"))
            {
                var name = m.Groups[1].Value.Trim();
                if (name.Equals("SettingNumber", StringComparison.OrdinalIgnoreCase)) name = policy;
                d[name] = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
            return d;
        }

        /// <summary>+1 = bigger is stronger, -1 = smaller is stronger, 0 = unknown.</summary>
        private static int Direction(string name)
        {
            var n = name.ToLowerInvariant();
            if (n.Contains("maximumpasswordage") || n.Contains("passwordagedays") || n.Contains("lockoutbadcount") || n.Contains("lockout threshold") || n.Contains("maxage")) return -1;
            if (n.Contains("length") || n.Contains("history") || n.Contains("complexity") || n.Contains("minimumpasswordage") || n.Contains("lockoutduration") || n.Contains("resetlockoutcount")) return 1;
            return 0;
        }

        private static bool ZeroMeansNever(string name) { var n = name.ToLowerInvariant(); return n.Contains("maximumpasswordage") || n.Contains("lockoutbadcount"); }

        // ---------------------------------------------------------------- Enforced: what would change

        /// <summary>
        /// Every setting whose winner would change if the link of <paramref name="gpoId"/> on <paramref name="linkedOn"/>
        /// were Enforced, on that container and every container below it that has links.
        /// </summary>
        public static List<EnforceFlip> EnforceImpact(AppConfig cfg, IGpoDirectory dir, SettingsCache cache, string gpoId, string linkedOn)
        {
            var all = dir.GetAllGpos();
            var domainDn = cfg.DomainDn;
            try { domainDn = dir.GetDomain().DistinguishedName ?? domainDn; } catch { }
            var kinds = new GpoKinds(cfg, all, domainDn);
            var isException = kinds.IsException(gpoId);
            var target = AppConfig.NormalizeDn(linkedOn);
            var containers = new List<string> { target };
            foreach (var c in SiteAnalyzer.AllLinks(dir).Keys)
                if (c.EndsWith("," + target, StringComparison.OrdinalIgnoreCase) && !containers.Contains(c, StringComparer.OrdinalIgnoreCase)) containers.Add(c);
            var ownLink = dir.GetLinks(target).FirstOrDefault(l => LinkOrdering.SameGpo(l.GpoId, gpoId));
            if (ownLink == null) return new List<EnforceFlip>();

            var settingsCache = new Dictionary<string, Dictionary<string, GpoSetting>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, GpoSetting> SettingsOf(string id)
            {
                var k = LinkOrdering.NormalizeGuid(id);
                if (settingsCache.TryGetValue(k, out var m)) return m;
                m = new Dictionary<string, GpoSetting>(StringComparer.OrdinalIgnoreCase);
                var g = kinds.Gpo(id);
                if (g != null) foreach (var s in cache.Get(g)) m[SiteAnalyzer.BaseKey(s.Key)] = s;
                return settingsCache[k] = m;
            }
            int Depth(string dn) => (AppConfig.NormalizeDn(dn) ?? "").Split(',').Length;

            var flips = new List<EnforceFlip>();
            var mine = SettingsOf(gpoId);
            foreach (var c in containers)
            {
                var before = dir.GetInheritance(c);
                var after = before.Where(l => !LinkOrdering.SameGpo(l.GpoId, gpoId)).Select(l => l.Clone()).ToList();
                var me = ownLink.Clone(); me.Target = target; me.Enforced = true; me.Enabled = true;
                // Enforced links come first, the one nearest the root winning.
                int at = after.TakeWhile(l => l.Enforced && Depth(l.Target) <= Depth(target)).Count();
                after.Insert(at, me);
                foreach (var kv in mine)
                {
                    LinkInfo Winner(List<LinkInfo> seq) => seq.FirstOrDefault(l => SettingsOf(l.GpoId).ContainsKey(kv.Key));
                    var wb = Winner(before); var wa = Winner(after);
                    if (wb == null || wa == null || LinkOrdering.SameGpo(wb.GpoId, wa.GpoId) || !LinkOrdering.SameGpo(wa.GpoId, gpoId)) continue;
                    var lost = SettingsOf(wb.GpoId)[kv.Key];
                    if (SettingDiff.SameValue(lost, kv.Value)) continue;
                    var loserKind = kinds.Of(wb);
                    if (flips.Any(f => f.Setting == kv.Value.DisplayName && LinkOrdering.SameGpo(f.Loser.GpoId, wb.GpoId))) continue;
                    var weaker = IsWeaker(kv.Value, lost, loserKind == GpoKind.Disa);
                    flips.Add(new EnforceFlip
                    {
                        Container = c, Setting = kv.Value.DisplayName, Category = kv.Value.Category, NewValue = kv.Value.Value,
                        Loser = new ConflictSide { GpoId = wb.GpoId, GpoName = wb.GpoName, Kind = loserKind, Value = lost.Value, LinkedOn = wb.Target, Enforced = wb.Enforced },
                        LoserIsDisa = loserKind == GpoKind.Disa, LoserIsOuSite = loserKind == GpoKind.SiteOu,
                        Weaker = weaker, SecurityCategory = IsSecurityCategory(kv.Value), ApprovedDeviation = isException && weaker,
                    });
                }
            }
            return flips;
        }
    }
}
