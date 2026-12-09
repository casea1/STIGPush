using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>Conflicts page: every setting two GPOs set differently, typed; Enforced links; link order; exception tags.</summary>
    public partial class MainWindow
    {
        private ConflictReport _conflicts;

        public sealed class ConflictVm : PillRow
        {
            public Conflict C { get; }
            public ConflictVm(Conflict c)
            {
                C = c;
                switch (c.Type)
                {
                    case ConflictType.Problem: PillText = "Problem"; Pill = PillTone.Red; break;
                    case ConflictType.Undocumented: PillText = "Undocumented deviation"; Pill = PillTone.Amber; break;
                    case ConflictType.ApprovedDeviation: PillText = "Approved deviation"; Pill = PillTone.Blue; break;
                    case ConflictType.ExpectedDisaWins: PillText = "Expected: DISA wins"; Pill = PillTone.Grey; break;
                    case ConflictType.ExpectedOuWins: PillText = "Expected: OU GPO wins"; Pill = PillTone.Grey; break;
                    default: PillText = "Site setting"; Pill = PillTone.Grey; break;
                }
            }
            public string Setting => CompareVm.LastPart(C.Setting);
            public string Winner => $"{C.Winner.GpoName}{(C.Winner.Enforced ? " (Enforced)" : "")} = {CompareVm.Plain(C.Winner.Value)}";
            public string Loser => $"{C.Loser.GpoName} = {CompareVm.Plain(C.Loser.Value)}";
            public string Where => C.ContainersText;
            public string Advice => C.Fixes.Count > 0 ? C.Note + "\n" + string.Join("\n", C.Fixes) : C.Note;
        }

        public sealed class EnforcedVm : PillRow
        {
            public EnforcedLinkRow R { get; }
            public EnforcedVm(EnforcedLinkRow r) { R = r; PillText = r.Approved ? "Approved" : "Not approved"; Pill = r.Approved ? PillTone.Green : PillTone.Red; }
            public string GpoName => R.GpoName;
            public string Where => AppConfig.FriendlyOu(R.Container) + (R.Approved ? "" :
                R.Kind == GpoKind.Default ? " · Default GPO: never Enforced" : R.Kind == GpoKind.Disa ? " · DISA GPO" : " · no EXCEPTION: tag");
        }

        public sealed class OrderVm
        {
            public LinkOrderIssue I { get; set; }
            public string Where => AppConfig.FriendlyOu(I.Container);
            public string GpoName => $"{I.GpoName} ({GpoKinds.Label(I.Kind)}, order {I.Order})";
            public string AboveIt => I.AboveIt;
        }

        private void LoadConflicts()
        {
            if (!RequireEngine()) return;
            RunOp("Checking every GPO conflict", () => Engine.AnalyzeConflicts(m => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = m))), r =>
            {
                _conflicts = r;
                foreach (var w in r.Warnings) AddLog(LogLevel.Warning, w);
                ShowConflicts();
            });
        }

        private void ConflictsRefresh_Click(object sender, RoutedEventArgs e) => LoadConflicts();

        private void ShowConflicts()
        {
            var r = _conflicts;
            if (r == null) return;
            int Count(params ConflictType[] t) => r.Conflicts.Count(c => t.Contains(c.Type));
            CfProblems.Content = "Problems · " + Count(ConflictType.Problem);
            CfUndoc.Content = "Undocumented · " + Count(ConflictType.Undocumented);
            CfDeviation.Content = "Approved deviations · " + Count(ConflictType.ApprovedDeviation);
            CfExpected.Content = "Expected · " + Count(ConflictType.ExpectedDisaWins, ConflictType.ExpectedOuWins, ConflictType.SiteOverride);
            CfAll.Content = "All · " + r.Conflicts.Count;
            var badEnforced = r.EnforcedLinks.Count(x => !x.Approved);
            ConflictsSummary.Text = $"{Count(ConflictType.Problem)} problem(s), {Count(ConflictType.Undocumented)} undocumented deviation(s), " +
                                    $"{r.EnforcedLinks.Count} Enforced link(s) ({badEnforced} not approved), {r.LinkOrder.Count} link(s) out of order, {r.TagIssues.Count} tag issue(s) · read {r.AnalyzedUtc.ToLocalTime():HH:mm}. " +
                                    $"Exception GPO = comment starts with {Cfg.ExceptionTag}";
            EnforcedTitle.Text = $"Enforced links · {r.EnforcedLinks.Count}" + (badEnforced > 0 ? $" ({badEnforced} not approved)" : "");
            EnforcedGrid.ItemsSource = r.EnforcedLinks.OrderBy(x => x.Approved).ThenBy(x => x.GpoName).Select(x => new EnforcedVm(x)).ToList();
            OrderTitle.Text = "Link order · " + (r.LinkOrder.Count == 0 ? "in order" : r.LinkOrder.Count + " out of order");
            OrderGrid.ItemsSource = r.LinkOrder.Select(i => new OrderVm { I = i }).ToList();
            TagsTitle.Text = "Exception tags · " + (r.TagIssues.Count == 0 ? "OK" : r.TagIssues.Count.ToString());
            TagList.ItemsSource = r.TagIssues.Count > 0 ? r.TagIssues
                : new List<string> { (Cfg.ExceptionGpos.Count == 0 ? "No ExceptionGpos list in config.json; " : "Every listed exception GPO is tagged. ") +
                                     $"Exception GPOs: comment starts with {Cfg.ExceptionTag}." };
            ConflictsFilter_Changed(null, null);
        }

        private IEnumerable<Conflict> FilteredConflicts()
        {
            var all = _conflicts?.Conflicts ?? new List<Conflict>();
            if (CfProblems.IsChecked == true) return all.Where(c => c.Type == ConflictType.Problem);
            if (CfUndoc.IsChecked == true) return all.Where(c => c.Type == ConflictType.Undocumented);
            if (CfDeviation.IsChecked == true) return all.Where(c => c.Type == ConflictType.ApprovedDeviation);
            if (CfExpected.IsChecked == true) return all.Where(c => c.Type == ConflictType.ExpectedDisaWins || c.Type == ConflictType.ExpectedOuWins || c.Type == ConflictType.SiteOverride);
            return all;
        }

        private void ConflictsFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (ConflictGrid == null) return;
            ConflictGrid.ItemsSource = FilteredConflicts().Select(c => new ConflictVm(c)).ToList();
        }

        private void ConflictFix_Click(object sender, RoutedEventArgs e)
        {
            if (!(ConflictGrid.SelectedItem is ConflictVm vm)) { MessageBox.Show(this, "Select a conflict first.", Title); return; }
            var c = vm.C;
            OverlapRow row = null;
            if (c.Winner.Kind == GpoKind.Disa && c.Loser.Kind != GpoKind.Disa)
                row = new OverlapRow
                {
                    DisaGpoId = c.Winner.GpoId, DisaGpoName = c.Winner.GpoName, SiteGpoId = c.Loser.GpoId, SiteGpoName = c.Loser.GpoName,
                    Key = c.Key, Setting = c.Setting, DisaValue = c.Winner.Value, SiteValue = c.Loser.Value, Why = c.Note, Targets = c.Containers.ToList(),
                    Outcome = c.Type == ConflictType.Problem ? Outcome.OverriddenByDisa : Outcome.ExpectedDisa,
                };
            else if (c.Winner.Kind == GpoKind.Default && c.Loser.Kind == GpoKind.Disa)
                row = new OverlapRow
                {
                    DisaGpoId = c.Loser.GpoId, DisaGpoName = c.Loser.GpoName, SiteGpoId = c.Winner.GpoId, SiteGpoName = c.Winner.GpoName,
                    Key = c.Key, Setting = c.Setting, DisaValue = c.Loser.Value, SiteValue = c.Winner.Value, Why = c.Note, Targets = c.Containers.ToList(),
                    Outcome = Outcome.DefaultWins,
                };
            if (row == null) { MessageBox.Show(this, vm.Advice, CompareVm.LastPart(c.Setting)); return; }
            FixRow(row, () => { _conflicts = null; LoadConflicts(); });
        }

        private void ConflictsExport_Click(object sender, RoutedEventArgs e)
        {
            if (_conflicts == null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"gpo-conflicts-{DateTime.Now:yyyyMMdd}.csv" };
            if (dlg.ShowDialog(this) != true) return;
            string Q(string v) { v = v ?? ""; if (v.Length > 0 && "=+-@".IndexOf(v[0]) >= 0) v = "'" + v; return "\"" + v.Replace("\"", "\"\"") + "\""; }
            var sb = new StringBuilder("Type,Setting,Winning GPO,Winning kind,Winning value,Losing GPO,Losing kind,Losing value,Where,Note,Fixes\r\n");
            foreach (var c in _conflicts.Conflicts)
                sb.Append(string.Join(",", new[] { c.Type.ToString(), c.Setting, c.Winner.GpoName, GpoKinds.Label(c.Winner.Kind), c.Winner.Value, c.Loser.GpoName, GpoKinds.Label(c.Loser.Kind), c.Loser.Value, c.ContainersText, c.Note, string.Join(" ", c.Fixes) }.Select(Q))).Append("\r\n");
            sb.Append("\r\nEnforced link,On,Approved,Note\r\n");
            foreach (var x in _conflicts.EnforcedLinks) sb.Append(string.Join(",", new[] { x.GpoName, AppConfig.FriendlyOu(x.Container), x.Approved ? "Yes" : "No", x.Note }.Select(Q))).Append("\r\n");
            sb.Append("\r\nOut of order,On,Below,Note\r\n");
            foreach (var i in _conflicts.LinkOrder) sb.Append(string.Join(",", new[] { i.GpoName, AppConfig.FriendlyOu(i.Container), i.AboveIt, i.Note }.Select(Q))).Append("\r\n");
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            AddLog(LogLevel.Success, "Exported " + dlg.FileName);
        }
    }
}
