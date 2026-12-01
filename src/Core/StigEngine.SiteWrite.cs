using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StigGpoManager.Core
{
    public enum WriteValueMode
    {
        /// <summary>Write the site GPO's value into another site GPO that wins on the OU (Overridden by DISA).</summary>
        KeepSiteValue,
        /// <summary>Add the entries DISA requires to the site GPO's list (Check rows: user rights, restricted groups).</summary>
        AddMissingDisaEntries,
        /// <summary>Write DISA's value into the site GPO, so both agree.</summary>
        UseDisaValue,
    }

    /// <summary>A planned write of one setting into one site GPO.</summary>
    public sealed class ValueWrite
    {
        public OverlapRow Row { get; set; }
        public WriteValueMode Mode { get; set; }
        public string TargetGpoId { get; set; }
        public string TargetGpoName { get; set; }
        public bool IsSecurity { get; set; }
        public bool Machine { get; set; } = true;
        public string Section { get; set; }
        public string IniKey { get; set; }
        public string OldIniValue { get; set; }
        public string NewIniValue { get; set; }
        public List<PolEntry> RegSet { get; } = new List<PolEntry>();
        public List<PolEntry> RegRemove { get; } = new List<PolEntry>();
        public bool HasChanges => IsSecurity ? !string.Equals(OldIniValue, NewIniValue, StringComparison.OrdinalIgnoreCase) : RegSet.Count + RegRemove.Count > 0;
    }

    public sealed partial class StigEngine
    {
        private AdmxIndex _admx;
        public AdmxIndex Admx => _admx ?? (_admx = AdmxIndex.Load(Config.EffectiveCentralStorePath, Config.Language));
        public void ReloadAdmx() => _admx = null;

        private GpoSetting SettingIn(string gpoId, string key)
        {
            var g = Directory.GetAllGpos().FirstOrDefault(x => LinkOrdering.SameGpo(x.Id, gpoId)) ?? throw new InvalidOperationException("GPO not found: " + gpoId);
            return SettingsCache.Get(g).FirstOrDefault(s => string.Equals(SiteAnalyzer.BaseKey(s.Key), key, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Site GPOs linked on <paramref name="targetDn"/> above every DISA GPO there: where a kept site value can be written.</summary>
        public List<LinkInfo> WinningSiteGpos(string targetDn)
        {
            var links = Directory.GetLinks(targetDn).Where(l => l.Enabled).OrderBy(l => l.Order).ToList();
            var firstDisa = links.FirstOrDefault(l => Config.IsDisaGpo(l.GpoName));
            return links.Where(l => Config.IsSiteGpo(l.GpoName) && (firstDisa == null || l.Order < firstDisa.Order)).ToList();
        }

        public OperationPlan PlanWriteValue(OverlapRow row, WriteValueMode mode, string targetGpoId, string targetGpoName, out ValueWrite write) =>
            PlanWriteValue(row, mode, targetGpoId, targetGpoName, null, out write);

        /// <param name="sourceGpoId">Where the value is read from instead of the row's site GPO (e.g. the previous DISA version, to keep its value).</param>
        public OperationPlan PlanWriteValue(OverlapRow row, WriteValueMode mode, string targetGpoId, string targetGpoName, string sourceGpoId, out ValueWrite write)
        {
            write = new ValueWrite { Row = row, Mode = mode, TargetGpoId = targetGpoId, TargetGpoName = targetGpoName };
            var plan = new OperationPlan { Title = $"Write \"{row.Setting}\" into {targetGpoName}" };
            if (!Config.IsSiteGpo(targetGpoName)) { plan.Blockers.Add(targetGpoName + " is a DISA GPO; the tool never edits DISA GPOs."); return plan; }
            var sourceId = sourceGpoId ?? (mode == WriteValueMode.UseDisaValue ? row.DisaGpoId : row.SiteGpoId);
            if (sourceId == null) { plan.Blockers.Add("No GPO holds the value to keep."); return plan; }
            var source = SettingIn(sourceId, row.Key);
            if (source == null) { plan.Blockers.Add("The setting was not found in the source GPO any more; refresh."); return plan; }
            write.Machine = string.Equals(source.Scope, "Computer", StringComparison.OrdinalIgnoreCase);

            var loc = SecTemplate.LocationOf(source);
            if (loc != null)
            {
                write.IsSecurity = true;
                write.Section = loc.Value.section; write.IniKey = loc.Value.key;
                var srcTpl = SecTemplate.Parse(Directory.ReadSecurityTemplate(sourceId));
                var value = srcTpl.Get(write.Section, write.IniKey);
                if (value == null) { plan.Blockers.Add($"[{write.Section}] {write.IniKey} is not in the source GPO's GptTmpl.inf."); return plan; }
                if (mode == WriteValueMode.AddMissingDisaEntries)
                {
                    if (!SecTemplate.IsListSection(write.Section)) { plan.Blockers.Add("Only user rights and restricted groups have entries to add."); return plan; }
                    var disa = SecTemplate.Parse(Directory.ReadSecurityTemplate(row.DisaGpoId)).Get(write.Section, write.IniKey);
                    if (disa == null) { plan.Blockers.Add("DISA's GptTmpl.inf does not have this line."); return plan; }
                    var list = SecTemplate.SplitList(value);
                    foreach (var e in SecTemplate.SplitList(disa)) if (!list.Contains(e, StringComparer.OrdinalIgnoreCase)) list.Add(e);
                    value = string.Join(",", list);
                }
                var target = Directory.ReadSecurityTemplate(targetGpoId);
                write.OldIniValue = target == null ? null : SecTemplate.Parse(target).Get(write.Section, write.IniKey);
                write.NewIniValue = value;
                if (write.HasChanges)
                    plan.Add("Security", targetGpoName, $"[{write.Section}] {write.IniKey}: {write.OldIniValue ?? "(not set)"} -> {write.NewIniValue}");
            }
            else
            {
                if (mode == WriteValueMode.AddMissingDisaEntries) { plan.Blockers.Add("Only user rights and restricted groups have entries to add."); return plan; }
                AdmxPolicy policy;
                if (string.Equals(source.Category, "AdministrativeTemplate", StringComparison.OrdinalIgnoreCase))
                {
                    policy = Admx.Find(source);
                    if (policy == null) { plan.Blockers.Add($"\"{source.DisplayName}\" was not found once in the Central Store's ADMX files; change it in GPMC."); return plan; }
                }
                else if (string.Equals(source.Category, "RegistrySetting", StringComparison.OrdinalIgnoreCase))
                {
                    var path = StripHive(source.DisplayName);
                    var slash = path.LastIndexOf('\\');
                    policy = new AdmxPolicy { DisplayName = source.DisplayName };
                    policy.Footprint.Add(slash < 0 ? (path, (string)null) : (path.Substring(0, slash), path.Substring(slash + 1)));
                }
                else { plan.Blockers.Add($"The tool cannot write {source.Category} settings; change it in GPMC."); return plan; }

                var src = Directory.ReadRegistryPol(sourceId, write.Machine).Where(policy.Covers).ToList();
                if (src.Count == 0) { plan.Blockers.Add("The source GPO's Registry.pol has no entries for this setting."); return plan; }
                if (src.Any(e => e.IsDeleteMarker && !e.ValueName.StartsWith("**del.", StringComparison.OrdinalIgnoreCase)))
                { plan.Blockers.Add("This setting uses a delete-all marker the tool cannot write; change it in GPMC."); return plan; }
                var tgt = Directory.ReadRegistryPol(targetGpoId, write.Machine).Where(policy.Covers).ToList();
                write.RegSet.AddRange(src.Where(e => !tgt.Any(t => t.SameAs(e))));
                write.RegRemove.AddRange(tgt.Where(t => !src.Any(e => string.Equals(e.Key, t.Key, StringComparison.OrdinalIgnoreCase)
                                                                      && string.Equals(Plain(e.ValueName), Plain(t.ValueName), StringComparison.OrdinalIgnoreCase))));
                foreach (var e in write.RegSet) plan.Add("Registry", targetGpoName, "Set " + e);
                foreach (var e in write.RegRemove) plan.Add("Registry", targetGpoName, "Remove " + e.Key + "\\" + e.ValueName);
            }
            if (!write.HasChanges) { plan.Warnings.Add(targetGpoName + " already has this value."); return plan; }
            plan.Changes.Insert(0, new PlannedChange { Kind = "Backup", Target = targetGpoName, Description = "Back up the GPO first (Backup-GPO)" });
            plan.Warnings.Add("Machines get the new value at their next Group Policy refresh.");
            return plan;
        }

        private static string Plain(string valueName) => (valueName ?? "").StartsWith("**del.", StringComparison.OrdinalIgnoreCase) ? valueName.Substring(6) : valueName ?? "";

        private static string StripHive(string path)
        {
            foreach (var h in new[] { "HKEY_LOCAL_MACHINE\\", "HKLM\\", "HKEY_CURRENT_USER\\", "HKCU\\" })
                if (path.StartsWith(h, StringComparison.OrdinalIgnoreCase)) return path.Substring(h.Length);
            return path;
        }

        public void ExecuteWriteValue(ValueWrite w)
        {
            if (!w.HasChanges) { Info("Nothing to write."); return; }
            if (!Config.IsSiteGpo(w.TargetGpoName)) throw new InvalidOperationException("Refusing to edit a DISA GPO.");
            var folder = Path.Combine(Config.BackupsFolder, "site-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            System.IO.Directory.CreateDirectory(folder);
            Do(null, "BackupGpo", w.TargetGpoName, () => Directory.BackupGpo(w.TargetGpoId, folder), "folder=" + folder);
            var detail = $"gpo={w.TargetGpoName}; setting={w.Row.Setting}; mode={w.Mode}; backup={folder}";
            if (w.IsSecurity)
            {
                var text = Directory.ReadSecurityTemplate(w.TargetGpoId);
                var tpl = text == null ? SecTemplate.New() : SecTemplate.Parse(text);
                tpl.Set(w.Section, w.IniKey, w.NewIniValue);
                Do(null, "SiteSetValue", w.TargetGpoName, () => Directory.WriteSecurityTemplate(w.TargetGpoId, tpl.ToString()),
                   detail + $"; old={w.OldIniValue}; new={w.NewIniValue}");
                var back = SecTemplate.Parse(Directory.ReadSecurityTemplate(w.TargetGpoId)).Get(w.Section, w.IniKey);
                if (!string.Equals(back, w.NewIniValue, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Read back [{w.Section}] {w.IniKey} = {back ?? "(missing)"}, expected {w.NewIniValue}. Restore from {folder} if needed.");
            }
            else
            {
                Do(null, "SiteSetValue", w.TargetGpoName, () =>
                {
                    foreach (var e in w.RegRemove) Directory.RemoveRegistryValue(w.TargetGpoId, w.Machine, e.Key, e.ValueName);
                    foreach (var e in w.RegSet) Directory.SetRegistryValue(w.TargetGpoId, w.Machine, e);
                }, detail + "; set=" + string.Join(" | ", w.RegSet) + "; removed=" + string.Join(" | ", w.RegRemove.Select(e => e.Key + "\\" + e.ValueName)));
                var back = Directory.ReadRegistryPol(w.TargetGpoId, w.Machine);
                var missing = w.RegSet.Where(e => !back.Any(b => b.SameAs(e))).ToList();
                if (missing.Count > 0) throw new InvalidOperationException("Read back is missing " + string.Join(", ", missing) + ". Restore from " + folder + " if needed.");
            }
            Ok($"{w.Row.Setting}: written into {w.TargetGpoName} and read back. Backup: {folder}");
        }
    }
}
