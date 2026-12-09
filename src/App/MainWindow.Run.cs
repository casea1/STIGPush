using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>An update after import: Compare with site GPOs, Pilot, Push (and Done / roll back).</summary>
    public partial class MainWindow
    {
        private enum Step { Compare = 0, Pilot = 1, Push = 2 }
        private Step _step;
        /// <summary>Compare rows of the open update, per imported item (null = not computed yet).</summary>
        private List<(RunItem item, List<OverlapRow> rows)> _compare;

        public sealed class StepItem
        {
            public int Index { get; set; }
            public string Name { get; set; }
            public string Detail { get; set; }
            public string Badge { get; set; }
            public Brush Fill { get; set; }
            public Brush Stroke { get; set; }
            public Brush BadgeInk { get; set; }
            public FontWeight Weight { get; set; }
            public TextDecorationCollection Underline { get; set; }
        }

        private void OpenRun(string runId)
        {
            if (!RequireEngine()) return;
            RunOp("Opening update", () =>
            {
                var run = Engine.Store.Load(runId);
                PackageScanResult scan = null;
                List<CentralStoreItem> store = new List<CentralStoreItem>();
                if (Core.Timeline.StageOf(run) == Stage.Prepare)
                {
                    scan = Engine.RescanPackage(run);
                    store = Engine.CompareCentralStore(scan);
                    ReadGposInAd();
                }
                return Tuple.Create(run, scan, store);
            }, t =>
            {
                bool same = _run?.RunId == t.Item1.RunId;
                _run = t.Item1;
                if (!same) _compare = null;
                var stage = Core.Timeline.StageOf(_run);
                if (stage == Stage.Prepare) { _scan = t.Item2; _storeItems = t.Item3; BuildTriage(); ShowImport(); return; }
                ShowView(RunView);
                EnterStep(stage == Stage.Done ? Step.Push : _run.PilotStartedUtc != null ? Step.Pilot : Step.Compare);
            });
        }

        private Step ActualStep() =>
            _run == null ? Step.Compare : Core.Timeline.StageOf(_run) == Stage.Done ? Step.Push : _run.PilotStartedUtc != null ? Step.Pilot : Step.Compare;

        private void Step_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.Tag is int i)) return;
            if (i > (int)ActualStep()) { StatusText.Text = $"Finish {(Step)(int)ActualStep()} first."; return; }
            EnterStep((Step)i);
        }

        private void EnterStep(Step step)
        {
            _step = step;
            RefreshRunHeader();
            ComparePanel.Visibility = step == Step.Compare ? Visibility.Visible : Visibility.Collapsed;
            PilotPanel.Visibility = step == Step.Pilot ? Visibility.Visible : Visibility.Collapsed;
            DonePanel.Visibility = step == Step.Push ? Visibility.Visible : Visibility.Collapsed;
            if (_run == null) return;
            if ((step == Step.Compare || step == Step.Pilot) && _compare == null) LoadCompare(then: () => { if (step == Step.Pilot) ShowPilot(); });
            else if (step == Step.Compare) ShowCompare();
            if (step == Step.Pilot && _compare != null) ShowPilot();
            if (step == Step.Push) ShowDone();
        }

        private void RefreshRunHeader()
        {
            var actual = ActualStep();
            var names = new[] { "Compare", "Pilot", "Push" };
            var accent = (Brush)FindResource("Accent");
            var success = (Brush)FindResource("Success");
            var line = new SolidColorBrush(Color.FromRgb(0xCB, 0xD2, 0xDB));
            var list = new List<StepItem>();
            for (int i = 0; i < 3; i++)
            {
                bool done = (int)actual > i || (i == 2 && Core.Timeline.StageOf(_run) == Stage.Done), current = !done && (int)actual == i;
                list.Add(new StepItem
                {
                    Index = i, Name = names[i], Badge = done ? "✓" : (i + 1).ToString(),
                    Detail = i == 1 && _run?.PilotStartedUtc != null && !done ? $"day {PilotDay()} of {Cfg.SoakDays}" : "",
                    Fill = done ? success : current ? accent : Brushes.White, Stroke = done ? success : current ? accent : line,
                    BadgeInk = done || current ? Brushes.White : (Brush)FindResource("Muted"),
                    Weight = (int)_step == i ? FontWeights.SemiBold : FontWeights.Normal,
                    Underline = (int)_step == i ? TextDecorations.Underline : null,
                });
            }
            Stepper.ItemsSource = list;
            RunTitle.Text = _step == Step.Compare ? "Compare with site GPOs" : _step == Step.Pilot ? "Pilot" : Core.Timeline.StageOf(_run) == Stage.Done ? "Pushed to production" : "Push";
            var n = _run?.Items.Count(i => i.NewGpoId != null) ?? 0;
            RunInfo.Text = _run == null ? "" : Core.Timeline.QuarterTitle(_run).Replace(" release", "") + " package · " + n + " GPO" + (n == 1 ? "" : "s");
        }

        private int PilotDay() => _run?.PilotStartedUtc == null ? 0 : (int)Math.Floor((DateTime.UtcNow - _run.PilotStartedUtc.Value).TotalDays) + 1;

        // ================================================================ compare

        private List<RunItem> ImportedItems() => _run?.Items.Where(i => i.NewGpoId != null && i.Status != ItemStatus.Failed).ToList() ?? new List<RunItem>();

        private void LoadCompare(Action then = null)
        {
            var run = _run;
            RunOp("Comparing with site GPOs", () =>
            {
                if (!run.History.Any(h => h.Phase == RunPhase.Reviewed.ToString())) Engine.Review(run);
                var list = new List<(RunItem, List<OverlapRow>)>();
                foreach (var item in ImportedItems())
                {
                    try { list.Add((item, Engine.AnalyzeItem(item))); }
                    catch (Exception ex) { AddLog(LogLevel.Warning, item.NewGpoName + ": " + ex.Message); list.Add((item, new List<OverlapRow>())); }
                }
                return list;
            }, list =>
            {
                _compare = list;
                _run = Engine.Store.Load(run.RunId);
                if (_step == Step.Compare) ShowCompare();
                then?.Invoke();
            });
        }

        private void CompareAgain_Click(object sender, RoutedEventArgs e) { _compare = null; LoadCompare(); }

        private IEnumerable<OverlapRow> AllCompareRows() => _compare?.SelectMany(c => c.rows) ?? Enumerable.Empty<OverlapRow>();

        private void ShowCompare()
        {
            var rows = AllCompareRows().ToList();
            int over = rows.Count(r => r.Outcome == Outcome.OverriddenByDisa || r.Outcome == Outcome.DefaultWins), check = rows.Count(r => r.Outcome == Outcome.Check);
            int fresh = rows.Count(r => r.Outcome == Outcome.DisaOnly), site = rows.Count(r => r.Outcome == Outcome.SiteApplies || r.Outcome == Outcome.SameValue);
            ChipOverridden.Content = "Overridden by DISA · " + over;
            ChipCheck.Content = "Check · " + check;
            ChipNew.Content = "New from DISA · " + fresh;
            ChipSite.Content = "Site GPO applies · " + site;
            CompareSummary.Text = over + check == 0 ? "Nothing overridden · nothing to check" : $"{over} overridden · {check} to check";
            StartPilotButton.Content = _run?.PilotStartedUtc != null ? "Go to pilot →" : "Start pilot →";
            CompareFilter_Changed(null, null);
        }

        private void CompareFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (CompareGrid == null || _compare == null) return;
            bool Show(OverlapRow r) =>
                r.Outcome == Outcome.OverriddenByDisa || r.Outcome == Outcome.DefaultWins ? ChipOverridden.IsChecked == true :
                r.Outcome == Outcome.Check ? ChipCheck.IsChecked == true :
                r.Outcome == Outcome.DisaOnly ? ChipNew.IsChecked == true : ChipSite.IsChecked == true;
            int Rank(Outcome o) => o == Outcome.OverriddenByDisa ? 0 : o == Outcome.Check ? 1 : o == Outcome.DisaOnly ? 3 : 2;
            var vms = new List<CompareVm>();
            foreach (var (item, rows) in _compare)
            {
                var title = $"{item.NewGpoName} · {string.Join(", ", item.ProdTargets.Select(AppConfig.FriendlyOu))}";
                vms.AddRange(rows.Where(Show).OrderBy(r => Rank(r.Outcome)).ThenBy(r => r.Setting).Select(r => new CompareVm(r, title)));
            }
            var view = new ListCollectionView(vms);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CompareVm.Group)));
            CompareGrid.ItemsSource = view;
        }

        private void CompareExport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"compare-{_run?.RunId}.csv" };
            if (dlg.ShowDialog(this) != true) return;
            var sb = new StringBuilder("DISA GPO,Setting,DISA,Site,Site GPO,Machines get,Why,OUs\r\n");
            foreach (var r in AllCompareRows())
                sb.Append(string.Join(",", new[] { r.DisaGpoName, r.Setting, r.DisaValue, r.SiteValue, r.SiteGpoName, PillRow.MachinesGet(r.Outcome, r.MissingEntries.Count).text, r.Why, r.TargetsText }
                    .Select(v => { v = v ?? ""; if (v.Length > 0 && "=+-@".IndexOf(v[0]) >= 0) v = "'" + v; return "\"" + v.Replace("\"", "\"\"") + "\""; }))).Append("\r\n");
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        }

        private void Fix_Click(object sender, RoutedEventArgs e)
        {
            if (!(CompareGrid.SelectedItem is CompareVm vm)) { MessageBox.Show(this, "Select a row first.", Title); return; }
            FixRow(vm.Row, () => { _compare = null; LoadCompare(); });
        }

        private void StartPilot_Click(object sender, RoutedEventArgs e)
        {
            if (_run?.PilotStartedUtc != null) { EnterStep(Step.Pilot); return; }
            var open = AllCompareRows().Count(r => r.Outcome == Outcome.OverriddenByDisa || r.Outcome == Outcome.Check);
            if (open > 0 && MessageBox.Show(this, $"{open} setting(s) are still overridden by DISA or need checking. Start the pilot anyway?\n\nThe pilot machines will get DISA's value for those.", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var run = _run;
            var items = Engine.PilotableItems(run);
            Push("Start pilot", () => Engine.PlanPilot(run, items), r => Engine.ExecutePilot(run, items, r.DcBackupConfirmed), () =>
            {
                _run = Engine.Store.Load(run.RunId);
                EnterStep(Step.Pilot);
            });
        }

        // ================================================================ fixes (shared by Compare, Site GPOs, DISA GPO detail)

        /// <summary>Asks how to settle one overlap, then plans, confirms and executes it.</summary>
        private void FixRow(OverlapRow row, Action after, string previousDisaGpoId = null, Action<string> keptIn = null)
        {
            if (!RequireEngine()) return;
            var target = row.Targets.FirstOrDefault();
            RunOp("Reading links", () =>
            {
                var winners = target == null ? new List<LinkInfo>() : Engine.WinningSiteGpos(target);
                var siteDescription = row.SiteGpoId == null ? null : _session.Directory.GetAllGpos().FirstOrDefault(g => LinkOrdering.SameGpo(g.Id, row.SiteGpoId))?.Description;
                var siteLinks = new List<string>();
                if (row.SiteGpoId != null)
                    foreach (var loc in _session.Directory.GetGpoLinkLocations(row.SiteGpoId).Where(l => l.Enabled)) siteLinks.Add(AppConfig.SomToDn(loc.SomPath));
                return Tuple.Create(winners, siteLinks, Cfg.HasExceptionTag(siteDescription));
            }, t =>
            {
                var w = new FixWindow(this, row, target, t.Item1, t.Item2, previousDisaGpoId, t.Item3, Cfg.ExceptionTag);
                if (w.ShowDialog() != true) return;
                var choice = w.Choice;
                Action done = () =>
                {
                    keptIn?.Invoke(choice.TargetGpoName);
                    _analysis = null;
                    after?.Invoke();
                    Analyze();
                };
                switch (choice.Kind)
                {
                    case FixKind.LinkAbove:
                        Push("Link site GPO above DISA", () => Engine.PlanLinkSiteAbove(row.SiteGpoId, row.SiteGpoName, target),
                             r => Engine.ExecuteLinkSiteAbove(row.SiteGpoId, row.SiteGpoName, target), done);
                        break;
                    case FixKind.Enforce:
                        Push("Enforce site GPO link", () => Engine.PlanEnforceSite(row.SiteGpoId, row.SiteGpoName, choice.Container),
                             r => Engine.ExecuteEnforceSite(row.SiteGpoId, row.SiteGpoName, choice.Container), done);
                        break;
                    case FixKind.Write:
                        ValueWrite write = null;
                        Push("Write value into " + choice.TargetGpoName, () => Engine.PlanWriteValue(row, choice.Mode, choice.TargetGpoId, choice.TargetGpoName, choice.SourceGpoId, out write),
                             r => Engine.ExecuteWriteValue(write), done);
                        break;
                    case FixKind.TagException:
                        Push("Mark as exception GPO", () => Engine.PlanTagException(row.SiteGpoId, row.SiteGpoName, choice.CcbRecord),
                             r => Engine.ExecuteTagException(row.SiteGpoId, row.SiteGpoName, choice.CcbRecord), done);
                        break;
                    case FixKind.DefaultLast:
                        Push("Put Default GPO last", () => Engine.PlanDefaultLast(row.SiteGpoId, row.SiteGpoName, choice.Container),
                             r => Engine.ExecuteDefaultLast(row.SiteGpoId, row.SiteGpoName, choice.Container), done);
                        break;
                    case FixKind.Leave:
                        Engine.LeaveOverlap(row, choice.Note);
                        AddLog(LogLevel.Info, $"Left as is: {row.Setting} ({row.SiteGpoName ?? row.DisaGpoName}).");
                        after?.Invoke();
                        break;
                }
            });
        }

        // ================================================================ pilot

        private void ShowPilot()
        {
            var run = _run;
            int soak = Cfg.SoakDays, day = PilotDay();
            DayTitle.Text = run.PilotStartedUtc == null ? "Pilot not started" : day > soak ? $"Day {day} · pilot complete" : $"Day {day} of {soak}";
            var days = new List<FactRow>();
            if (run.PilotStartedUtc != null)
            {
                var start = run.PilotStartedUtc.Value.ToLocalTime().Date;
                for (int i = 0; i < Math.Max(1, Math.Min(soak, 21)); i++)
                {
                    var d = start.AddDays(i);
                    var tone = i + 1 < day ? PillTone.Green : i + 1 == day ? PillTone.Blue : PillTone.None;
                    days.Add(new FactRow { PillText = d.ToString("ddd d", CultureInfo.InvariantCulture), Pill = tone });
                }
            }
            DayStrip.ItemsSource = days.Select(f => new DayVm(f.PillText, f.Pill)).ToList();
            ProblemsPill.Background = run.Problems.Count == 0 ? Tone.GreenBg : Tone.AmberBg;
            ProblemsPillText.Foreground = run.Problems.Count == 0 ? Tone.GreenFg : Tone.AmberFg;
            ProblemsPillText.Text = run.Problems.Count == 0 ? "No problems logged" : $"{run.Problems.Count} problem{(run.Problems.Count == 1 ? "" : "s")} logged";
            ProblemList.ItemsSource = run.Problems.OrderByDescending(p => p.Utc).Select(p => new ProblemVm
            {
                Text = p.Text,
                Detail = $"{p.Utc.ToLocalTime():d MMM HH:mm} · {p.User}" + (p.Setting != null ? " · " + p.Setting : "") + (p.KeptIn != null ? " · kept in " + p.KeptIn : ""),
            }).ToList();

            var changing = AllCompareRows().Where(r => r.Outcome == Outcome.DisaOnly && r.DisaChange != ChangeKind.Removed || r.Outcome == Outcome.OverriddenByDisa).ToList();
            ChangingButton.Content = $"Settings changing ({changing.Count})";
            CausedByGrid.ItemsSource = changing.OrderBy(r => r.Outcome == Outcome.OverriddenByDisa ? 0 : 1).ThenBy(r => r.Setting)
                .Select(r => new CausedByVm { Setting = CompareVm.LastPart(r.Setting), Gpo = ShortGpo(r.DisaGpoName), Row = r }).ToList();

            ShowGate();
            var soakDone = run.PilotStartedUtc != null && day > soak;
            var opens = run.PilotStartedUtc?.ToLocalTime().Date.AddDays(soak);
            PushOpens.Text = run.PilotStartedUtc == null ? "" : soakDone ? "Pilot complete" : "Push opens " + opens.Value.ToString("ddd d MMM", CultureInfo.InvariantCulture);
            PushButton.IsEnabled = soakDone && run.PilotStartedUtc != null;
            PushEarlyButton.Visibility = soakDone || run.PilotStartedUtc == null ? Visibility.Collapsed : Visibility.Visible;
            StopPilotButton.IsEnabled = run.PilotStartedUtc != null;

            var items = ImportedItems();
            var locations = new List<PilotLocationVm>();
            foreach (var g in items.SelectMany(i => i.PilotMode == PilotMode.OU ? i.PilotTargets.Select(t => (where: t, group: (string)null, item: i))
                                                                            : i.ProdTargets.Select(t => (where: t, group: i.PilotGroup, item: i)))
                                   .GroupBy(x => x.where + "|" + x.group, StringComparer.OrdinalIgnoreCase))
            {
                var first = g.First();
                locations.Add(new PilotLocationVm
                {
                    Location = AppConfig.FriendlyOu(first.where) + (first.group != null ? $" (group {first.group})" : ""),
                    Machines = "…", Gpos = string.Join(", ", g.Select(x => ShortGpo(x.item.NewGpoName)).Distinct()),
                    PillText = run.PilotStartedUtc == null ? "not linked" : "✓ " + run.PilotStartedUtc.Value.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture),
                    Pill = run.PilotStartedUtc == null ? PillTone.Grey : PillTone.Green,
                });
            }
            PilotGrid.ItemsSource = locations;
            RefreshRunHeader();
            // Machine counts are a read of AD each; done off the UI thread.
            var dir = _session.Directory;
            var keys = items.SelectMany(i => i.PilotMode == PilotMode.OU ? i.PilotTargets.Select(t => (t, (string)null)) : i.ProdTargets.Select(t => (t, i.PilotGroup)))
                            .Distinct().ToList();
            Task.Run(() => keys.Select(k =>
            {
                try { return k.Item2 != null ? "group" : dir.GetComputersUnder(k.Item1).Count.ToString(); } catch { return "?"; }
            }).ToList()).ContinueWith(t =>
            {
                if (t.IsFaulted) return;
                for (int i = 0; i < Math.Min(t.Result.Count, locations.Count); i++) locations[i].Machines = t.Result[i];
                PilotGrid.Items.Refresh();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>"DoD WinSvr2025 MS STIG Comp v1r5" -> "WinSvr2025 MS STIG Comp v1r5".</summary>
        private string ShortGpo(string name)
        {
            var p = Cfg?.DisaGpoPrefix ?? "";
            return name != null && p.Length > 0 && name.StartsWith(p, StringComparison.OrdinalIgnoreCase) ? name.Substring(p.Length) : name;
        }

        public sealed class DayVm
        {
            public DayVm(string text, PillTone t)
            {
                PillText = text;
                PillBg = t == PillTone.Green ? Tone.SolidGreen : t == PillTone.Blue ? Tone.SolidBlue : Tone.Faint;
                PillFg = t == PillTone.None ? Tone.FaintInk : Brushes.White;
            }
            public string PillText { get; }
            public Brush PillBg { get; }
            public Brush PillFg { get; }
        }

        private void ShowGate()
        {
            if (_run?.Gate == null)
                GateText.Text = Cfg.RequireScanGate ? "Scan results: none yet (needed before Push)" : "";
            else
                GateText.Text = (_run.Gate.Passed ? "✓ Scans: " : "✖ Scans: ") + _run.Gate.Summary;
            GateText.Foreground = (Brush)FindResource(_run?.Gate == null ? "Muted" : _run.Gate.Passed ? "Success" : "Danger");
        }

        private void LogProblem_Click(object sender, RoutedEventArgs e) => LogProblem(keep: false);
        private void LogKeep_Click(object sender, RoutedEventArgs e) => LogProblem(keep: true);

        private void LogProblem(bool keep)
        {
            if (_run == null || !RequireEngine()) return;
            var text = (ProblemText.Text ?? "").Trim();
            if (text.Length == 0) { MessageBox.Show(this, "Describe what happened first.", Title); return; }
            var cause = CausedByGrid.SelectedItem as CausedByVm;
            var run = _run;
            if (!keep)
            {
                RunOp("Logging problem", () => Engine.LogProblem(run, text, cause?.Setting, cause?.Row?.DisaGpoName), _ => { ProblemText.Text = ""; ShowPilot(); });
                return;
            }
            if (cause == null) { MessageBox.Show(this, "Select the setting that caused it.", Title); return; }
            var item = run.Items.FirstOrDefault(i => LinkOrdering.SameGpo(i.NewGpoId, cause.Row.DisaGpoId));
            string prevId = null;
            if (cause.Row.Outcome == Outcome.DisaOnly)
            {
                if (cause.Row.DisaChange == ChangeKind.Added) { MessageBox.Show(this, "This setting is new in DISA's GPO: machines had no value before, so there is nothing to keep. Log it, and set what you need in a site GPO with GPMC.", Title); return; }
                prevId = item?.PreviousGpoId;
                if (prevId == null) { MessageBox.Show(this, "The previous version is not known for this GPO.", Title); return; }
            }
            FixRow(cause.Row, () => { ProblemText.Text = ""; _compare = null; LoadCompare(ShowPilot); }, prevId,
                   keptIn => Engine.LogProblem(run, text, cause.Setting, cause.Row.DisaGpoName, keptIn));
        }

        private void SettingsChanging_Click(object sender, RoutedEventArgs e)
        {
            var rows = (CausedByGrid.ItemsSource as List<CausedByVm>)?.Select(c => c.Row).ToList() ?? new List<OverlapRow>();
            var grid = new System.Windows.Controls.DataGrid { IsReadOnly = true, ItemsSource = rows.Select(r => new CompareVm(r, "")).ToList() };
            foreach (var (h, p, w) in new[] { ("Setting", "Setting", 2.0), ("Now", "Disa", 1.0), ("Before", "Site", 1.0), ("Why", "Why", 1.4) })
                grid.Columns.Add(new System.Windows.Controls.DataGridTextColumn { Header = h, Binding = new Binding(p), Width = new System.Windows.Controls.DataGridLength(w, System.Windows.Controls.DataGridLengthUnitType.Star) });
            new Window { Title = "Settings the pilot machines get", Owner = this, Width = 1000, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new System.Windows.Controls.DockPanel { Margin = new Thickness(12), Children = { grid } } }.ShowDialog();
        }

        private void PilotRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_run == null || !RequireEngine()) return;
            var run = _run;
            var items = ImportedItems();
            RunOp("Listing pilot computers", () => items.SelectMany(i => i.PilotMode == PilotMode.OU ? i.PilotTargets : new List<string>())
                                                         .Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(t => _session.Directory.GetComputersUnder(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                computers => RefreshComputers(run, computers, "pilot"));
        }

        private void PushRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_run == null || !RequireEngine()) return;
            var run = _run;
            RunOp("Listing computers", () => Engine.RefreshTargets(run), computers => RefreshComputers(run, computers, "production"));
        }

        private void RefreshComputers(RunState run, List<string> computers, string what)
        {
            if (computers.Count == 0) { MessageBox.Show(this, $"No computers were found under the {what} OUs (a pilot group refreshes at the next interval).", Title); return; }
            var rows = computers.Select(c => new RefreshRow { Computer = c }).ToList();
            RefreshGrid.ItemsSource = rows;
            RefreshGrid.Visibility = Visibility.Visible;
            var plan = new OperationPlan { Title = "Refresh Group Policy (Invoke-GPUpdate -Force -RandomDelayInMinutes 0)" };
            foreach (var r in rows) plan.Add("GPUpdate", r.Computer, "Force a policy refresh");
            plan.Warnings.Add("Some settings (user rights, services) need a logoff or reboot to take effect.");
            if (!ConfirmWindow.Ask(this, plan).Confirmed) return;
            var byName = rows.ToDictionary(x => x.Computer, StringComparer.OrdinalIgnoreCase);
            RunOp("Refreshing policy", () => Engine.ExecuteRefresh(run, computers, res => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (byName.TryGetValue(res.Computer, out var row)) { row.Result = res.Success ? "OK" : "FAILED"; row.Message = res.Message; }
            }))), results =>
            {
                AddLog(results.All(x => x.Success) ? LogLevel.Success : LogLevel.Warning, $"Policy refresh: {results.Count(x => x.Success)} OK, {results.Count(x => !x.Success)} failed.");
                if (_step == Step.Pilot) MessageBox.Show(this, string.Join("\n", results.Select(x => $"{x.Computer}: {(x.Success ? "OK" : "FAILED " + x.Message)}")), "Policy refresh");
            });
        }

        private void BrowseScan_Click(object sender, RoutedEventArgs e)
        {
            if (_run == null || !RequireEngine()) return;
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Scan results (*.ckl;*.cklb;*.xml)|*.ckl;*.cklb;*.xml|All files|*.*", Multiselect = true, Title = "Pilot scan results (SCC / Evaluate-STIG)" };
            if (dlg.ShowDialog(this) != true) return;
            var run = _run;
            var files = dlg.FileNames;
            RunOp($"Importing {files.Length} scan result file(s)", () =>
            {
                foreach (var f in files)
                {
                    try { Engine.ImportScanResult(run, f, StigEngine.StagePilot); }
                    catch (Exception ex) { AddLog(LogLevel.Error, $"{Path.GetFileName(f)}: {ex.Message}"); }
                }
                return Engine.EvaluateGate(run);
            }, g =>
            {
                _run = Engine.Store.Load(run.RunId);
                ShowGate();
                if (!g.Passed) ShowFindings(g);
            });
        }

        private void ShowFindings(ScanGateResult g)
        {
            var rows = g.Blocking.Select(f => new FindingRow { Finding = f }).Concat(g.Expected.Select(x => new FindingRow { Finding = x.Finding, Entry = x.Entry })).ToList();
            var w = new FindingsWindow(this, rows);
            if (w.ShowDialog() != true || w.ToAdd.Count == 0) return;
            var dlg = new InputWindow(this, "Accept as exceptions",
                $"{w.ToAdd.Count} finding(s): {string.Join(", ", w.ToAdd.Select(r => r.VulnId).Distinct())}. A justification is required.",
                "Site GPO that sets it", "Justification", "POA&M / risk acceptance reference");
            if (dlg.ShowDialog() != true) return;
            var v = dlg.Values;
            if (string.IsNullOrWhiteSpace(v[1])) { MessageBox.Show(this, "A justification is required; nothing was added.", Title); return; }
            var register = Engine.LoadRegister();
            foreach (var r in w.ToAdd.GroupBy(r => r.VulnId + "|" + r.Stig).Select(x => x.First()))
                register.Entries.Add(new ExceptionEntry { VulnId = r.VulnId, StigName = r.Stig, ExceptionGpo = v[0], Justification = v[1], PoamReference = v[2], DateAdded = DateTime.UtcNow, AddedBy = _session.User });
            var run = _run;
            RunOp("Saving exceptions", () => { Engine.SaveRegister(register); return Engine.EvaluateGate(run); }, _ => { _run = Engine.Store.Load(run.RunId); ShowGate(); });
        }

        private void StopPilot_Click(object sender, RoutedEventArgs e) { if (_run != null) Rollback(_run); }

        private void Push_Click(object sender, RoutedEventArgs e)
        {
            var run = _run;
            var items = Engine.PromotableItems(run);
            if (items.Count == 0) { MessageBox.Show(this, "Nothing is ready to push. Start the pilot first.", Title); return; }
            if (sender == PushEarlyButton &&
                MessageBox.Show(this, $"The pilot has run {PilotDay() - 1} of {Cfg.SoakDays} days. Push now?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            RunOp("Checking before push", () => Engine.EvaluatePromotionChecks(run), checks =>
            {
                var failed = checks.Where(c => c.Status == CheckStatus.Fail).ToList();
                if (failed.Count > 0) { MessageBox.Show(this, string.Join("\n", failed.Select(c => c.Name + ": " + c.Detail)), "Not ready to push", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                Push("Push to production", () => Engine.PlanPromote(run, items), r => Engine.ExecutePromote(run, r.TypedWord, items, r.DcBackupConfirmed), () =>
                {
                    _run = Engine.Store.Load(run.RunId);
                    EnterStep(Step.Push);
                    _analysis = null; Analyze();
                    if (MessageBox.Show(this, "Pushed. Refresh policy on the affected computers now?\n\nSome settings still need a logoff or reboot.", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                        Dispatcher.BeginInvoke(new Action(() => PushRefresh_Click(null, null)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                });
            });
        }

        // ================================================================ done / roll back

        private void ShowDone()
        {
            var run = _run;
            bool done = Core.Timeline.StageOf(run) == Stage.Done;
            DoneTitle.Text = run.Phase == RunPhase.RolledBack ? "Rolled back" : done ? "In production" : "Not pushed yet";
            DoneDetail.Text = done && run.PromotedUtc.HasValue
                ? $"Pushed {run.PromotedUtc.Value.ToLocalTime():d MMM yyyy HH:mm} · the previous versions' links are off and kept, so Roll back puts everything back in one step."
                : "Push from the pilot step.";
            DoneGrid.ItemsSource = ImportedItems().Select(i => new DoneVm
            {
                Name = i.NewGpoName, Targets = string.Join(", ", i.ProdTargets.Select(AppConfig.FriendlyOu)), Previous = i.PreviousGpoName ?? "—",
                PillText = i.Status == ItemStatus.Promoted ? "In production" : i.Status == ItemStatus.RolledBack ? "Rolled back" : i.Status.ToString(),
                Pill = i.Status == ItemStatus.Promoted ? PillTone.Green : i.Status == ItemStatus.RolledBack ? PillTone.Grey : PillTone.Blue,
            }).ToList();
            RollbackButton.IsEnabled = Engine.RollbackableItems(run).Count > 0;
        }

        private void Rollback_Click(object sender, RoutedEventArgs e) { if (_run != null) Rollback(_run); }

        private void Rollback(RunState run)
        {
            var items = Engine.RollbackableItems(run);
            if (items.Count == 0) { MessageBox.Show(this, "Nothing to roll back: this update is not linked anywhere.", Title); return; }
            Push("Roll back " + Core.Timeline.QuarterTitle(run), () => Engine.PlanRollback(run, items), r => Engine.ExecuteRollback(run, items, r.DcBackupConfirmed), () =>
            {
                _run = Engine.Store.Load(run.RunId);
                _analysis = null; Analyze();
                ShowView(HomeView);
            });
        }
    }
}
