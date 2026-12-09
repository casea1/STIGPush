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

        /// <summary>Every setting two GPOs set differently, typed; Enforced links; link order; exception tags.</summary>
        public ConflictReport AnalyzeConflicts(Action<string> progress = null) => ConflictAnalyzer.Analyze(Config, Directory, SettingsCache, progress);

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

        /// <summary>
        /// Enforcing a link is allowed only for an exception GPO (comment starting with the exception tag), never for the
        /// Default Domain / Default Domain Controllers Policy. The plan lists every setting whose winner would change,
        /// flagging a DISA GPO or an OU site GPO that would lose, and a value weaker than the one it replaces (an approved
        /// deviation when the GPO is a tagged exception).
        /// </summary>
        public OperationPlan PlanEnforceSite(string siteGpoId, string siteGpoName, string targetDn)
        {
            var plan = new OperationPlan { Title = $"Enforce {siteGpoName} on {AppConfig.FriendlyOu(targetDn)}", ConfirmationWord = "ENFORCE" };
            var l = Directory.GetLinks(targetDn).FirstOrDefault(x => LinkOrdering.SameGpo(x.GpoId, siteGpoId));
            if (l == null) { plan.Blockers.Add($"{siteGpoName} is not linked on {targetDn}."); return plan; }
            if (l.Enforced) { plan.Warnings.Add("Already enforced."); return plan; }
            var gpo = Directory.GetAllGpos().FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, siteGpoId));
            if (GpoKinds.IsDefault(siteGpoId, siteGpoName))
                plan.Blockers.Add($"{siteGpoName} must always lose to the DISA GPOs on its OU; the tool never enforces it. Put it last in the link order instead.");
            else if (Config.IsDisaGpo(siteGpoName))
                plan.Blockers.Add("DISA GPOs are never enforced by the tool.");
            else if (!Config.HasExceptionTag(gpo?.Description))
                plan.Blockers.Add($"Only exception GPOs may be Enforced, and the comment of {siteGpoName} does not start with {Config.ExceptionTag}. " +
                                  "Fix the conflict with the link order or a site GPO on that OU, or mark it as an exception with its CCB record first.");

            List<EnforceFlip> flips;
            try { flips = ConflictAnalyzer.EnforceImpact(Config, Directory, SettingsCache, siteGpoId, targetDn); }
            catch (Exception ex) { plan.Blockers.Add("Cannot work out what Enforced would change: " + ex.Message); return plan; }

            foreach (var f in flips)
            {
                var flags = new List<string>();
                if (f.LoserIsDisa) flags.Add("DISA GPO loses");
                if (f.LoserIsOuSite) flags.Add("planned OU override loses");
                if (f.Weaker) flags.Add(f.ApprovedDeviation ? "approved deviation" : "WEAKER than today");
                plan.Add(f.ApprovedDeviation ? "Deviation" : flags.Count > 0 ? "FLAG" : "Wins", AppConfig.FriendlyOu(f.Container),
                         $"{f.Setting}: {f.Loser.GpoName} ({GpoKinds.Label(f.Loser.Kind)}) = {f.Loser.Value}  ->  {siteGpoName} = {f.NewValue}" +
                         (flags.Count > 0 ? "   [" + string.Join("; ", flags) + "]" : ""));
            }
            if (flips.Count == 0) plan.Warnings.Add("Enforcing changes no setting today; it only matters if a GPO below starts setting the same thing.");
            var flagged = flips.Where(f => !f.ApprovedDeviation && (f.LoserIsDisa || f.LoserIsOuSite || f.Weaker)).ToList();
            if (flagged.Count > 0)
                plan.Warnings.Add($"{flagged.Count} setting(s) flagged: a DISA GPO or a planned OU override would lose, or the new value is weaker. Read each FLAG line.");
            var deviations = flips.Count(f => f.ApprovedDeviation);
            if (deviations > 0)
                plan.Warnings.Add($"{deviations} setting(s) are approved deviations from DISA ({Config.ExceptionTag} {siteGpoName}). The matching SCAP checks need an ISSM exception or POA&M.");
            if (plan.Blockers.Count == 0)
                plan.Changes.Insert(0, new PlannedChange { Kind = "Enforce", Target = AppConfig.FriendlyOu(targetDn), Description = $"Set the link of {siteGpoName} to Enforced ({flips.Count} setting(s) change winner)" });
            return plan;
        }

        /// <summary>A Default GPO beating DISA: take Enforced off its link and put it last on that container.</summary>
        public OperationPlan PlanDefaultLast(string gpoId, string gpoName, string container)
        {
            var plan = new OperationPlan { Title = $"Put {gpoName} last on {AppConfig.FriendlyOu(container)}" };
            var links = Directory.GetLinks(container).OrderBy(l => l.Order).ToList();
            var me = links.FirstOrDefault(l => LinkOrdering.SameGpo(l.GpoId, gpoId));
            if (me == null) { plan.Blockers.Add($"{gpoName} is not linked on {container}."); return plan; }
            if (me.Enforced) plan.Add("Unenforce", AppConfig.FriendlyOu(container), $"Remove Enforced from {gpoName}");
            if (me.Order != links.Count) plan.Add("Move", AppConfig.FriendlyOu(container), $"Move {gpoName} from order {me.Order} to {links.Count} (last, below the DISA GPOs)");
            if (plan.Changes.Count == 0) plan.Warnings.Add($"{gpoName} is already last and not enforced here; it may win through another link.");
            return plan;
        }

        public void ExecuteDefaultLast(string gpoId, string gpoName, string container)
        {
            var links = Directory.GetLinks(container).OrderBy(l => l.Order).ToList();
            var me = links.First(l => LinkOrdering.SameGpo(l.GpoId, gpoId));
            var before = string.Join(" | ", links.Select(l => l.Order + ":" + l.GpoName + (l.Enforced ? "(enforced)" : "")));
            if (me.Enforced) Do(null, "SiteUnenforce", container, () => Directory.SetLinkEnforced(gpoId, container, false), "gpo=" + gpoName);
            if (me.Order != links.Count) Do(null, "SetLinkOrder", container, () => Directory.SetLinkOrder(gpoId, container, links.Count), $"gpo={gpoName}; before={before}");
            Ok($"{gpoName} is last on {AppConfig.FriendlyOu(container)} and not enforced.");
        }

        /// <summary>Marks a site GPO as an approved exception: its comment gets the exception tag and the CCB record.</summary>
        public OperationPlan PlanTagException(string gpoId, string gpoName, string ccbRecord)
        {
            var plan = new OperationPlan { Title = $"Mark {gpoName} as an exception GPO" };
            if (Config.IsDisaGpo(gpoName)) { plan.Blockers.Add("DISA GPOs are never edited."); return plan; }
            if (GpoKinds.IsDefault(gpoId, gpoName)) { plan.Blockers.Add("The Default GPOs cannot be exception GPOs: they must lose to the DISA GPOs."); return plan; }
            if (string.IsNullOrWhiteSpace(ccbRecord)) { plan.Blockers.Add("A CCB record (number or reference) is required."); return plan; }
            var old = Directory.GetAllGpos().FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, gpoId))?.Description;
            if (Config.HasExceptionTag(old)) { plan.Warnings.Add("Already tagged as an exception."); return plan; }
            plan.Add("Comment", gpoName, $"\"{old ?? ""}\"  ->  \"{TaggedDescription(old, ccbRecord)}\"");
            plan.Warnings.Add("Its settings that differ from DISA become approved deviations: the matching SCAP checks need an ISSM exception or POA&M.");
            return plan;
        }

        public string TaggedDescription(string old, string ccbRecord) =>
            $"{Config.ExceptionTag.Trim()} {ccbRecord.Trim()}" + (string.IsNullOrWhiteSpace(old) ? "" : " | " + old.Trim());

        public void ExecuteTagException(string gpoId, string gpoName, string ccbRecord)
        {
            var old = Directory.GetAllGpos().FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, gpoId))?.Description;
            var text = TaggedDescription(old, ccbRecord);
            Do(null, "TagException", gpoName, () => Directory.SetGpoDescription(gpoId, text), $"gpo={gpoName}; ccb={ccbRecord}; was={old}");
            Ok($"{gpoName} is now an exception GPO ({ccbRecord}).");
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
