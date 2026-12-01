using System;
using System.Collections.Generic;
using System.Linq;

namespace StigGpoManager.Core
{
    public enum TriageGroup
    {
        /// <summary>A newer version of a STIG already in use.</summary>
        Update,
        /// <summary>A STIG with no mapping yet (Chrome, Office, Adobe ...): offered, never ticked by default.</summary>
        NewStig,
        /// <summary>The same version is already in AD.</summary>
        InUse,
        /// <summary>Local Policy copies, duplicates, older versions, unreadable versions.</summary>
        NotImported,
    }

    public sealed class TriageRow
    {
        public ImportCandidate Candidate { get; set; }
        public TriageGroup Group { get; set; }
        /// <summary>Highest version of this STIG already in AD (Update / InUse rows).</summary>
        public StigVersion CurrentVersion { get; set; }
        /// <summary>For a new STIG: the GPO name template it would get ("DoD Google Chrome {Version}").</summary>
        public string NewTemplate { get; set; }
        public string Reason { get; set; }
        public string Name => Candidate.Backup.DisplayName;
        public string VersionText => Candidate.Version?.ToString() ?? "?";
        public string CurrentText => CurrentVersion?.ToString() ?? "";
    }

    /// <summary>Splits a package into "updates for STIGs you use" and "new STIGs you could add".</summary>
    public static class PackageTriage
    {
        public static List<TriageRow> Triage(List<ImportCandidate> candidates, AppConfig cfg, IEnumerable<string> gposInAd)
        {
            var names = gposInAd.ToList();
            var rows = new List<TriageRow>();
            foreach (var c in candidates)
            {
                var row = new TriageRow { Candidate = c };
                if (MappingResolver.IsLocalPolicy(c.Backup)) { row.Group = TriageGroup.NotImported; row.Reason = "Local Policy copy"; }
                else if (c.Version == null) { row.Group = TriageGroup.NotImported; row.Reason = "version not found in the name"; }
                else if (c.Mapping != null)
                {
                    row.CurrentVersion = names.Select(n => c.Mapping.VersionOfName(n)).Where(v => v != null).OrderByDescending(v => v).FirstOrDefault();
                    if (c.AlreadyInAd || (row.CurrentVersion != null && row.CurrentVersion.CompareTo(c.Version) == 0)) { row.Group = TriageGroup.InUse; c.Skip = true; }
                    else if (row.CurrentVersion != null && row.CurrentVersion.CompareTo(c.Version) > 0) { row.Group = TriageGroup.NotImported; row.Reason = $"older than {row.CurrentVersion} in use"; c.Skip = true; }
                    else if (c.Skip && c.Problem != null) { row.Group = TriageGroup.NotImported; row.Reason = c.Problem; }
                    else row.Group = TriageGroup.Update;
                }
                else
                {
                    row.Group = TriageGroup.NewStig;
                    row.NewTemplate = TemplateFor(c.Backup.DisplayName, cfg);
                    c.Skip = true;
                    if (row.NewTemplate == null) { row.Group = TriageGroup.NotImported; row.Reason = "version not found in the name"; }
                }
                rows.Add(row);
            }
            // Two backups giving the same new template: keep the newest version, mark the rest.
            foreach (var g in rows.Where(r => r.Group == TriageGroup.NewStig).GroupBy(r => r.NewTemplate, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var r in g.OrderByDescending(r => r.Candidate.Version).Skip(1)) { r.Group = TriageGroup.NotImported; r.Reason = "older copy of " + g.First().Name; }
            return rows;
        }

        /// <summary>"DoD Google Chrome v2r9" -> "DoD Google Chrome {Version}", with the DISA prefix added if missing.</summary>
        public static string TemplateFor(string backupName, AppConfig cfg)
        {
            var t = ConfigDetector.TemplateOf((backupName ?? "").Trim());
            if (t == null) return null;
            var prefix = cfg.DisaGpoPrefix ?? "";
            if (prefix.Length > 0 && !t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) t = prefix + t;
            return t;
        }

        /// <summary>A mapping for a new STIG; the caller adds it to the config once the admin picked where it goes.</summary>
        public static GpoMapping NewMapping(TriageRow row, AppConfig cfg, IEnumerable<string> prodTargets, IEnumerable<string> pilotTargets)
        {
            if (row.NewTemplate == null) throw new InvalidOperationException(row.Name + ": no version in the name.");
            var m = new GpoMapping
            {
                NameTemplate = row.NewTemplate,
                Match = ConfigDetector.SuggestMatch(row.NewTemplate, cfg.DisaGpoPrefix),
                ProdTargets = prodTargets.Select(AppConfig.NormalizeDn).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                PilotTargets = (pilotTargets ?? Enumerable.Empty<string>()).Select(AppConfig.NormalizeDn).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            };
            if (!m.IsMatch(row.Name)) m.Match = System.Text.RegularExpressions.Regex.Escape(row.NewTemplate.Replace("{Version}", "").Trim());
            if (cfg.Mappings.Any(x => string.Equals(x.Key, m.Key, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"A mapping named {m.NameTemplate} already exists.");
            if (m.ProdTargets.Count == 0) throw new InvalidOperationException("Pick at least one OU for " + row.Name + ".");
            return m;
        }

        /// <summary>Adds the mapping and points the candidate at it so the normal import path takes it.</summary>
        public static void Adopt(TriageRow row, GpoMapping m, AppConfig cfg)
        {
            cfg.Mappings.Add(m);
            row.Candidate.Mapping = m;
            row.Candidate.AllMatches = new List<GpoMapping> { m };
            row.Candidate.Skip = false;
            row.Candidate.Problem = null;
            row.Group = TriageGroup.Update;
        }
    }
}
