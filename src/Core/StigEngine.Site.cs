using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StigGpoManager.Core
{
    /// <summary>Site GPO analysis and the fixes the Compare page offers.</summary>
    public sealed partial class StigEngine
    {
        private SettingsCache _settingsCache;
        public SettingsCache SettingsCache => _settingsCache ?? (_settingsCache = new SettingsCache(Directory, Config.ReportCacheFolder));

        public SiteAnalysis AnalyzeSite(Action<string> progress = null) => SiteAnalyzer.AnalyzeCurrent(Config, Directory, SettingsCache, progress);

        /// <summary>Compare rows for an imported (not yet linked) item, as it will be once linked on its production OUs.</summary>
        public List<OverlapRow> AnalyzeItem(RunItem item)
        {
            var m = Config.Mappings.FirstOrDefault(x => x.Key == item.MappingKey) ?? throw new InvalidOperationException("No mapping " + item.MappingKey);
            var gpo = Directory.GetAllGpos().FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, item.NewGpoId))
                      ?? throw new InvalidOperationException(item.NewGpoName + " is not in AD.");
            List<GpoSetting> prev = null;
            if (!string.IsNullOrEmpty(item.PreviousGpoId))
            {
                var p = Directory.GetAllGpos().FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, item.PreviousGpoId));
                if (p != null) prev = SettingsCache.Get(p);
            }
            var replace = Directory.GetAllGpos().Where(g => m.VersionOfName(g.DisplayName) != null && !LinkOrdering.SameGpo(g.Id, gpo.Id)).Select(g => g.Id);
            return SiteAnalyzer.AnalyzeCandidate(Config, Directory, SettingsCache, m.Key, gpo, m.ProdTargets, replace, prev);
        }

        // ---------------------------------------------------------------- fixes

        /// <summary>Link (or move) a site GPO on <paramref name="targetDn"/> directly above the highest DISA GPO there.</summary>
        public OperationPlan PlanLinkSiteAbove(string siteGpoId, string siteGpoName, string targetDn)
        {
            var plan = new OperationPlan { Title = $"Link {siteGpoName} above DISA on {AppConfig.FriendlyOu(targetDn)}" };
            if (!Config.IsSiteGpo(siteGpoName)) { plan.Blockers.Add(siteGpoName + " is a DISA GPO."); return plan; }
            if (!Directory.ContainerExists(targetDn)) { plan.Blockers.Add(targetDn + " does not exist."); return plan; }
            var links = Directory.GetLinks(targetDn).OrderBy(l => l.Order).ToList();
            var firstDisa = links.FirstOrDefault(l => Config.IsDisaGpo(l.GpoName));
            var mine = links.FirstOrDefault(l => LinkOrdering.SameGpo(l.GpoId, siteGpoId));
            int want = firstDisa?.Order ?? (mine?.Order ?? 1);
            if (mine == null) plan.Add("Link", targetDn, $"Link {siteGpoName} at position {want}" + (firstDisa != null ? $" (above {firstDisa.GpoName})" : ""));
            else
            {
                if (!mine.Enabled) plan.Add("Enable", targetDn, $"Enable the link of {siteGpoName}");
                if (firstDisa != null && mine.Order > firstDisa.Order) plan.Add("Move", targetDn, $"Move {siteGpoName} from {mine.Order} to {want} (above {firstDisa.GpoName})");
            }
            if (plan.Changes.Count == 0) plan.Warnings.Add($"{siteGpoName} is already above the DISA GPOs on {AppConfig.FriendlyOu(targetDn)}.");
            plan.Warnings.Add("Machines under this OU get the site GPO's settings at their next refresh.");
            return plan;
        }

        public void ExecuteLinkSiteAbove(string siteGpoId, string siteGpoName, string targetDn)
        {
            var before = string.Join(" | ", Directory.GetLinks(targetDn).OrderBy(l => l.Order).Select(l => l.Order + ":" + l.GpoName + (l.Enabled ? "" : "(off)")));
            var links = Directory.GetLinks(targetDn).OrderBy(l => l.Order).ToList();
            var firstDisa = links.FirstOrDefault(l => Config.IsDisaGpo(l.GpoName));
            var mine = links.FirstOrDefault(l => LinkOrdering.SameGpo(l.GpoId, siteGpoId));
            int want = firstDisa?.Order ?? 1;
            if (mine == null) Do(null, "SiteLink", targetDn, () => Directory.NewLink(siteGpoId, targetDn, want, true), $"gpo={siteGpoName}; before={before}");
            else
            {
                if (!mine.Enabled) Do(null, "SiteLinkEnable", targetDn, () => Directory.SetLinkEnabled(siteGpoId, targetDn, true), $"gpo={siteGpoName}");
                if (firstDisa != null && mine.Order > firstDisa.Order)
                    Do(null, "SiteLinkMove", targetDn, () => Directory.SetLinkOrder(siteGpoId, targetDn, want), $"gpo={siteGpoName}; before={before}");
            }
            var after = Directory.GetLinks(targetDn).OrderBy(l => l.Order).ToList();
            var a = after.First(l => LinkOrdering.SameGpo(l.GpoId, siteGpoId));
            var d = after.FirstOrDefault(l => Config.IsDisaGpo(l.GpoName));
            if (d != null && a.Order > d.Order) throw new InvalidOperationException($"{siteGpoName} is still below {d.GpoName} on {targetDn}.");
            Ok($"{siteGpoName} is above the DISA GPOs on {AppConfig.FriendlyOu(targetDn)}.");
        }

        public OperationPlan PlanEnforceSite(string siteGpoId, string siteGpoName, string targetDn)
        {
            var plan = new OperationPlan { Title = $"Enforce {siteGpoName} on {AppConfig.FriendlyOu(targetDn)}" };
            var l = Directory.GetLinks(targetDn).FirstOrDefault(x => LinkOrdering.SameGpo(x.GpoId, siteGpoId));
            if (l == null) { plan.Blockers.Add($"{siteGpoName} is not linked on {targetDn}."); return plan; }
            if (l.Enforced) { plan.Warnings.Add("Already enforced."); return plan; }
            plan.Add("Enforce", targetDn, $"Enforce the link of {siteGpoName}");
            plan.Warnings.Add("An enforced link beats every non-enforced GPO below it, including all DISA GPOs and block inheritance. Every setting it has wins, not only this one.");
            return plan;
        }

        public void ExecuteEnforceSite(string siteGpoId, string siteGpoName, string targetDn, bool enforced = true)
        {
            Do(null, enforced ? "SiteEnforce" : "SiteUnenforce", targetDn, () => Directory.SetLinkEnforced(siteGpoId, targetDn, enforced), "gpo=" + siteGpoName);
            Ok($"{siteGpoName} on {AppConfig.FriendlyOu(targetDn)}: {(enforced ? "enforced" : "not enforced")}.");
        }

        /// <summary>Records a decision to leave an overlap as it is (shown in the change log).</summary>
        public void LeaveOverlap(OverlapRow row, string note) =>
            Audit.Write(null, "LeaveOverlap", row.SiteGpoName, "Success", null, $"setting={row.Setting}; disa={row.DisaGpoName}; note={note}");

        public PilotProblem LogProblem(RunState run, string text, string setting, string disaGpo, string keptIn = null)
        {
            var p = new PilotProblem { Utc = DateTime.UtcNow, User = User, Text = text, Setting = setting, DisaGpo = disaGpo, KeptIn = keptIn };
            run.Problems.Add(p);
            Save(run);
            Audit.Write(run.RunId, "PilotProblem", disaGpo ?? "", "Success", null, $"setting={setting}; note={text}" + (keptIn != null ? "; kept in=" + keptIn : ""));
            return p;
        }

        // ---------------------------------------------------------------- manual backup

        /// <summary>
        /// Backs up every GPO (Backup-GPO -All) into backups\gpo-&lt;stamp&gt;-manual and writes links.csv beside it: every
        /// link in the domain with its container, link order, enabled and enforced state, which a GPO backup does not hold.
        /// Changes nothing in AD. Returns the folder.
        /// </summary>
        public string BackupEverything(Action<string> progress = null)
        {
            var dir = Path.Combine(Config.BackupsFolder, $"gpo-{DateTime.Now:yyyyMMdd-HHmmss}-manual");
            System.IO.Directory.CreateDirectory(dir);
            progress?.Invoke("Backing up all GPOs ...");
            Do(null, "BackupAllGpos", dir, () => Directory.BackupAllGpos(dir), "manual");
            progress?.Invoke("Recording link order ...");
            var links = SiteAnalyzer.AllLinks(Directory);
            var csv = new System.Text.StringBuilder("Container,LinkOrder,GPO,GpoId,Enabled,Enforced\r\n");
            foreach (var kv in links.OrderBy(k => k.Key.Split(',').Length).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                foreach (var l in kv.Value.OrderBy(l => l.Order))
                    csv.Append(string.Join(",", new[] { kv.Key, l.Order.ToString(), l.GpoName, l.GpoId, l.Enabled ? "Yes" : "No", l.Enforced ? "Yes" : "No" }
                        .Select(v => "\"" + (v ?? "").Replace("\"", "\"\"") + "\""))).Append("\r\n");
            File.WriteAllText(Path.Combine(dir, "links.csv"), csv.ToString(), new System.Text.UTF8Encoding(true));
            var n = Directory.GetAllGpos().Count;
            Ok($"Backed up {n} GPO(s) and the link order of {links.Count} container(s) to {dir}");
            return dir;
        }

        // ---------------------------------------------------------------- custom templates

        public List<StoreTemplate> ListTemplates() =>
            TemplateStore.List(Config.EffectiveCentralStorePath, Config.Language, TemplateManifest.Load(Config.TemplateManifestPath));

        public List<CentralStoreItem> CompareTemplates(string zipOrFolder, List<string> warnings) =>
            CentralStore.Compare(TemplateStore.FromZipOrFolder(zipOrFolder, Config.Language, Path.Combine(Config.WorkingFolder, "cache"), warnings), Config.EffectiveCentralStorePath);

        public void ExecuteAddTemplates(IEnumerable<CentralStoreItem> items, string sourceLabel)
        {
            var copies = items.Where(i => i.WillCopy).ToList();
            if (copies.Count == 0) { Info("Nothing to copy."); return; }
            var store = Config.EffectiveCentralStorePath;
            var zip = Do(null, "BackupCentralStore", store, () => CentralStore.BackupStore(store, Config.BackupsFolder, DateTime.Now));
            Ok("Central Store backed up to " + zip);
            var manifest = TemplateManifest.Load(Config.TemplateManifestPath);
            try
            {
                foreach (var i in copies)
                {
                    Do(null, "AddTemplate", i.TargetPath, () => CentralStore.CopyItem(i),
                       $"source={sourceLabel}; revision={i.PackageRevision}; was={i.StoreRevision}; sha256={i.Source.Sha256}");
                    manifest.Record(i.Source.RelativeTarget, sourceLabel, "Custom", i.Source.Sha256);
                }
            }
            finally { manifest.Save(); }
            Ok($"{copies.Count} template file(s) added to the Central Store. No GPO was changed.");
        }
    }
}
