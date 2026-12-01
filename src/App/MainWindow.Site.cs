using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>Site GPOs page and a DISA GPO's detail page.</summary>
    public partial class MainWindow
    {
        private List<SiteGpoRow> _siteRows = new List<SiteGpoRow>();
        private SiteGpoSummary _site;

        private void RefreshSiteList()
        {
            if (_analysis == null)
            {
                SiteHeaderText.Text = Engine == null ? "Not connected." : "Reading ...";
                if (Engine != null && !IsBusy) Analyze();
                return;
            }
            var a = _analysis;
            SiteHeaderText.Text = $"{a.SiteGpos.Count} GPOs linked in the domain that are not DISA GPOs · {a.SiteGpos.Count(s => s.Overridden > 0)} with settings overridden by DISA · read {a.AnalyzedUtc.ToLocalTime():HH:mm}";
            _siteRows = a.SiteGpos.Select(SiteRowFor).ToList();
            SiteFilter_Changed(null, null);
            if (_site != null) SelectSite(_site.Id);
        }

        private void SiteRefresh_Click(object sender, RoutedEventArgs e) => Analyze();

        private void SiteFilter_Changed(object sender, TextChangedEventArgs e)
        {
            var q = (SiteFilter.Text ?? "").Trim();
            SiteGrid.ItemsSource = _siteRows.Where(r => q.Length == 0 || r.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        private void SelectSite(string id)
        {
            var row = (SiteGrid.ItemsSource as List<SiteGpoRow>)?.FirstOrDefault(r => LinkOrdering.SameGpo(r.Summary.Id, id));
            if (row != null) { SiteGrid.SelectedItem = row; SiteGrid.ScrollIntoView(row); }
        }

        private void SiteGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(SiteGrid.SelectedItem is SiteGpoRow r) || _analysis == null) return;
            _site = r.Summary;
            SiteDetailName.Text = r.Name;
            SiteDetailInfo.Text = $"Linked on {r.LinkedOn} · {r.Summary.SettingCount} settings · {r.Summary.Overlaps} also set by DISA" + (r.Summary.Overridden > 0 ? $" · {r.Summary.Overridden} overridden by DISA" : "");
            var a = _analysis;
            var id = r.Summary.Id;
            RunOp("Reading " + r.Name, () =>
            {
                var gpos = _session.Directory.GetAllGpos();
                var gpo = gpos.FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, id));
                var settings = gpo == null ? new List<GpoSetting>() : Engine.SettingsCache.Get(gpo);
                // Other site GPOs that set the same thing (already read for the analysis, so from the cache).
                var others = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in a.SiteGpos.Where(s => !LinkOrdering.SameGpo(s.Id, id)))
                {
                    var g = gpos.FirstOrDefault(x => LinkOrdering.SameGpo(x.Id, s.Id));
                    if (g == null) continue;
                    foreach (var k in Engine.SettingsCache.Get(g).Select(x => SiteAnalyzer.BaseKey(x.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!others.TryGetValue(k, out var l)) others[k] = l = new List<string>();
                        l.Add(s.Name);
                    }
                }
                return Tuple.Create(settings, others);
            }, t =>
            {
                var rows = new List<SiteSettingVm>();
                foreach (var s in t.Item1)
                {
                    var key = SiteAnalyzer.BaseKey(s.Key);
                    var overlap = a.Rows.Where(x => LinkOrdering.SameGpo(x.SiteGpoId, id) && string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase))
                                        .OrderBy(x => x.Outcome == Outcome.OverriddenByDisa ? 0 : x.Outcome == Outcome.Check ? 1 : 2).FirstOrDefault();
                    var also = new List<string>();
                    if (overlap != null) also.Add(ShortGpo(overlap.DisaGpoName));
                    if (t.Item2.TryGetValue(key, out var o)) also.AddRange(o);
                    var vm = new SiteSettingVm { Setting = CompareVm.LastPart(s.DisplayName), Value = CompareVm.Plain(s.Value), AlsoSetBy = also.Count == 0 ? "—" : string.Join(", ", also), Row = overlap };
                    if (overlap != null) { var (txt, tone) = PillRow.MachinesGet(overlap.Outcome, overlap.MissingEntries.Count); vm.PillText = txt; vm.Pill = tone; }
                    rows.Add(vm);
                }
                SiteSettingsGrid.ItemsSource = rows.OrderBy(x => x.Row == null ? 9 : x.Row.Outcome == Outcome.OverriddenByDisa ? 0 : x.Row.Outcome == Outcome.Check ? 1 : 2).ThenBy(x => x.Setting).ToList();
            });
        }

        private void SiteFix_Click(object sender, RoutedEventArgs e)
        {
            if (!(SiteSettingsGrid.SelectedItem is SiteSettingVm vm) || vm.Row == null) { MessageBox.Show(this, "Select a setting that DISA also sets.", Title); return; }
            FixRow(vm.Row, () => { });
        }

        private void OpenGpmc_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo("gpmc.msc") { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, "Cannot start GPMC: " + ex.Message, Title); }
        }

        // ================================================================ DISA GPO detail

        private GpoMapping _stig;

        private void OpenStig(GpoMapping m)
        {
            if (m == null || !RequireEngine()) return;
            _stig = m;
            ShowView(StigView);
            StigTitle.Text = m.NameTemplate.Replace("{Version}", "").Trim();
            StigInfo.Text = "Production " + string.Join(", ", m.ProdTargets.Select(AppConfig.FriendlyOu)) +
                            (m.PilotTargets.Count > 0 ? " · pilot " + string.Join(", ", m.PilotTargets.Select(AppConfig.FriendlyOu)) : "");
            var a = _analysis;
            StigOverlapGrid.ItemsSource = a?.Rows.Where(r => r.MappingKey == m.Key)
                .OrderBy(r => r.Outcome == Outcome.OverriddenByDisa ? 0 : r.Outcome == Outcome.Check ? 1 : 2).ThenBy(r => r.Setting)
                .Select(r => new CompareVm(r, "")).ToList();
            var log = ChangeLog.From(new AuditLog(Cfg.AuditLogPath, _session.User).ReadAll());
            var family = m.NameTemplate.Replace("{Version}", "").Trim();
            StigHistoryGrid.ItemsSource = log.Where(l => (l.What ?? "").IndexOf(family, StringComparison.OrdinalIgnoreCase) >= 0 || (l.Detail ?? "").IndexOf(family, StringComparison.OrdinalIgnoreCase) >= 0 || m.VersionOfName(l.Where) != null).Take(200).ToList();
            RunOp("Reading versions", () =>
            {
                var gpos = _session.Directory.GetAllGpos().Where(g => m.VersionOfName(g.DisplayName) != null).ToList();
                var links = SiteAnalyzer.AllLinks(_session.Directory);
                return gpos.Select(g =>
                {
                    var where = links.Where(kv => kv.Value.Any(l => LinkOrdering.SameGpo(l.GpoId, g.Id))).ToList();
                    bool prod = where.Any(kv => m.ProdTargets.Any(t => AppConfig.DnEquals(t, kv.Key)) && kv.Value.Any(l => l.Enabled && LinkOrdering.SameGpo(l.GpoId, g.Id)));
                    bool pilot = where.Any(kv => m.PilotTargets.Any(t => AppConfig.DnEquals(t, kv.Key)) && kv.Value.Any(l => l.Enabled && LinkOrdering.SameGpo(l.GpoId, g.Id)));
                    bool off = where.Count > 0 && !where.Any(kv => kv.Value.Any(l => l.Enabled && LinkOrdering.SameGpo(l.GpoId, g.Id)));
                    var vm = new VersionVm { Gpo = g, Version = m.VersionOfName(g.DisplayName).ToString(), Name = g.DisplayName, Created = g.CreationTime.ToString("d MMM yyyy") };
                    vm.PillText = prod ? "Production" : pilot ? "Pilot" : off ? "Link off" : where.Count > 0 ? "Linked" : "Not linked";
                    vm.Pill = prod ? PillTone.Green : pilot ? PillTone.Blue : PillTone.Grey;
                    return (vm, v: m.VersionOfName(g.DisplayName));
                }).OrderByDescending(x => x.v).Select(x => x.vm).ToList();
            }, list => VersionsGrid.ItemsSource = list);
        }

        private void StigFix_Click(object sender, RoutedEventArgs e)
        {
            if (!(StigOverlapGrid.SelectedItem is CompareVm vm)) { MessageBox.Show(this, "Select an overlap first.", Title); return; }
            FixRow(vm.Row, () => { });
        }

        private void StigCleanup_Click(object sender, RoutedEventArgs e)
        {
            if (_stig == null || !RequireEngine()) return;
            var m = _stig;
            RunOp("Finding old versions", () => Engine.GetCleanupCandidates().Where(c => c.MappingKey == m.Key).ToList(), list =>
            {
                if (list.Count == 0) { MessageBox.Show(this, "No old versions can be deleted: the tool keeps the version in use, the one before it (for roll back), and anything still linked.", Title); return; }
                Push("Delete old versions", () => Engine.PlanCleanup(list), r => Engine.ExecuteCleanup(list, r.TypedWord), () => OpenStig(m));
            });
        }
    }
}
