using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>
    /// Home (DISA STIGs in use, site GPOs), Import package, an update's Compare / Pilot / Push, Site GPOs, a DISA
    /// GPO's detail, Change log, Settings and Central Store. Every AD change goes through Plan -> ConfirmWindow ->
    /// Execute on a background thread.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly Session _session;
        private readonly ObservableCollection<LogLine> _log = new ObservableCollection<LogLine>();
        private List<CheckResult> _lastPreflight;
        /// <summary>Current production compared with the site GPOs (null = not read yet).</summary>
        private SiteAnalysis _analysis;
        private FrameworkElement _currentView;

        public bool IsBusy { get; private set; }
        public bool ExitRequested { get; set; }
        public event Action RunChanged;

        private StigEngine Engine => _session.Engine;
        private AppConfig Cfg => _session.Config;

        public MainWindow(Session session)
        {
            InitializeComponent();
            _session = session;
            LogList.ItemsSource = _log;
            VersionText.Text = "v" + Installer.Version;
            Title = "STIG GPO Manager " + Installer.Version;
            if (session.IsDemo)
            {
                Title = "STIG GPO Manager " + Installer.Version + " - DEMO (simulated domain, no AD changes)";
                HeaderBorder.Background = new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E));
                session.Engine.Log += AddLog;
            }
            _currentView = HomeView;
            Loaded += (s, e) => Connect();
            Closed += (s, e) => _session.Dispose();
        }

        // ================================================================ infrastructure

        private void AddLog(LogLevel level, string text)
        {
            Brush brush = level == LogLevel.Error ? Brushes.Firebrick : level == LogLevel.Warning ? Brushes.DarkOrange : level == LogLevel.Success ? Brushes.DarkGreen : Brushes.Black;
            var line = new LogLine { Text = $"{DateTime.Now:HH:mm:ss} {text}", Brush = brush };
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _log.Add(line);
                while (_log.Count > 5000) _log.RemoveAt(0);
                LogList.ScrollIntoView(line);
                if (level != LogLevel.Info) StatusText.Text = text;
            }));
        }

        private void AddCommand(string text) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ShowCommands.IsChecked != true) return;
            var line = new LogLine { Text = $"{DateTime.Now:HH:mm:ss}     {text}", Brush = Brushes.SteelBlue };
            _log.Add(line);
            LogList.ScrollIntoView(line);
        }));

        private void LogToggle_Changed(object sender, RoutedEventArgs e)
        {
            var on = LogToggle.IsChecked == true;
            LogList.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            ShowCommands.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetBusy(bool busy, string text = null)
        {
            IsBusy = busy;
            Busy.Visibility = busy ? Visibility.Visible : Visibility.Hidden;
            Busy.IsIndeterminate = busy;
            StatusText.Text = busy ? text + " ..." : "Ready";
            Views.IsEnabled = !busy;
            ImportButton.IsEnabled = !busy;
        }

        /// <summary>Runs work off the UI thread; errors are logged and shown; then continues on the UI thread.</summary>
        private void RunOp<T>(string title, Func<T> work, Action<T> done = null)
        {
            if (IsBusy) { MessageBox.Show(this, "Another operation is still running.", Title); return; }
            SetBusy(true, title);
            AddLog(LogLevel.Info, "== " + title);
            Task.Run(work).ContinueWith(t =>
            {
                SetBusy(false);
                if (t.IsFaulted)
                {
                    var ex = t.Exception.GetBaseException();
                    AddLog(LogLevel.Error, title + " failed: " + ex.Message);
                    MessageBox.Show(this, ex.Message, title + " failed", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                else
                {
                    try { done?.Invoke(t.Result); }
                    catch (Exception ex) { AddLog(LogLevel.Error, ex.Message); MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
                }
                UpdateHeader();
                RunChanged?.Invoke();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void RunOp(string title, Action work, Action done = null) =>
            RunOp<object>(title, () => { work(); return null; }, _ => done?.Invoke());

        /// <summary>Plan (read-only) -> show exact changes -> confirm -> execute.</summary>
        private void Push(string title, Func<OperationPlan> plan, Action<ConfirmResult> execute, Action after = null)
        {
            if (!RequireEngine()) return;
            RunOp("Preparing: " + title, plan, p =>
            {
                var r = ConfirmWindow.Ask(this, p);
                if (!r.Confirmed) { AddLog(LogLevel.Info, title + ": cancelled, nothing changed."); return; }
                RunOp(title, () => execute(r), after);
            });
        }

        private bool RequireEngine()
        {
            if (Engine != null) return true;
            MessageBox.Show(this, "Not connected to the domain. Settings shows what is wrong; the setup wizard fixes the configuration.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            ShowView(SettingsView);
            return false;
        }

        private static void Open(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
            else if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        private void ShowView(FrameworkElement view)
        {
            _currentView = view;
            foreach (UIElement child in Views.Children) child.Visibility = child == view ? Visibility.Visible : Visibility.Collapsed;
            var active = view == ConflictsView ? NavConflicts : view == SiteView ? NavSite : view == StoreView ? NavStore : view == LogView ? NavLog : view == SettingsView ? NavSettings
                       : view == HomeView || view == StigView || view == RunView || view == ImportView ? NavHome : null;
            foreach (var b in new[] { NavHome, NavSite, NavConflicts, NavStore, NavLog, NavSettings })
            {
                b.Background = b == active ? new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)) : Brushes.Transparent;
                b.Foreground = b == active ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
                b.FontWeight = b == active ? FontWeights.SemiBold : FontWeights.Normal;
            }
            if (view == HomeView) RefreshHome();
            if (view == LogView) LoadChangeLog();
            if (view == SettingsView) RefreshSettings();
            if (view == StoreView) LoadStore();
            if (view == SiteView) RefreshSiteList();
            if (view == ConflictsView && _conflicts == null && Engine != null && !IsBusy) LoadConflicts();
        }

        private void UpdateHeader()
        {
            HeaderText.Text = Cfg == null ? "not configured" : $"{Cfg.Domain}  •  DC {_session.Directory?.Server ?? "not connected"}";
        }

        private void NavHome_Click(object sender, RoutedEventArgs e) => ShowView(HomeView);
        private void NavSite_Click(object sender, RoutedEventArgs e) => ShowView(SiteView);
        private void NavConflicts_Click(object sender, RoutedEventArgs e) => ShowView(ConflictsView);
        private void NavStore_Click(object sender, RoutedEventArgs e) => ShowView(StoreView);
        private void NavLog_Click(object sender, RoutedEventArgs e) => ShowView(LogView);
        private void NavSettings_Click(object sender, RoutedEventArgs e) => ShowView(SettingsView);

        // ================================================================ connect

        private void Connect()
        {
            UpdateHeader();
            ShowView(HomeView);
            ConfigPathText.Text = _session.ConfigPath + (_session.IsDemo ? "   (DEMO: simulated domain, nothing touches Active Directory)" : "");
            foreach (var i in _session.Issues) AddLog(i.IsError ? LogLevel.Error : LogLevel.Warning, "Config: " + i.Message);
            if (Cfg == null || !_session.ConfigValid)
            {
                _lastPreflight = _session.Preflight(false);
                RefreshHome();
                return;
            }
            bool dcdiag = DcDiagCheck.IsChecked == true && !_session.IsDemo;
            RunOp("Checking the domain", () =>
            {
                if (!_session.IsDemo)
                {
                    try { _session.Connect(AddLog, AddCommand); }
                    catch (Exception ex) { AddLog(LogLevel.Error, ex.Message); }
                }
                return _session.Preflight(dcdiag);
            }, results =>
            {
                _lastPreflight = results;
                var fails = results.Count(r => r.Status == CheckStatus.Fail);
                AddLog(fails == 0 ? LogLevel.Success : LogLevel.Warning, $"Checks: {results.Count(r => r.Status == CheckStatus.Pass)} passed, {results.Count(r => r.Status == CheckStatus.Warning)} warnings, {fails} failed.");
                RefreshHome();
                if (Engine != null) Analyze();
            });
        }

        /// <summary>Reads every DISA and site GPO and compares them (reports are cached by modification time).</summary>
        private void Analyze(Action then = null)
        {
            if (Engine == null) return;
            RunOp("Reading DISA and site GPOs", () =>
            {
                var a = Engine.AnalyzeSite(m => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = m)));
                LoadActiveRunPackage();
                return a;
            }, a =>
            {
                _analysis = a;
                foreach (var w in a.Warnings) AddLog(LogLevel.Warning, w);
                AddLog(LogLevel.Success, $"{a.DisaGpos.Count} DISA GPO(s) in production, {a.SiteGpos.Count} site GPO(s), {a.Rows.Select(r => r.Key).Distinct().Count()} overlapping setting(s).");
                if (_currentView == HomeView) RefreshHome();
                if (_currentView == SiteView) RefreshSiteList();
                then?.Invoke();
            });
        }

        // ================================================================ home

        private List<RunState> LoadRuns() =>
            Cfg == null ? new List<RunState>() : new RunStore(Cfg.RunsFolder).LoadAll(m => AddLog(LogLevel.Warning, m));

        /// <summary>The update in progress: package loaded, imported, or in pilot (a pushed or closed one is history).</summary>
        private static RunState ActiveRun(List<RunState> runs) =>
            runs.FirstOrDefault(r => !r.Hidden && r.Phase != RunPhase.Closed && r.Phase != RunPhase.RolledBack && Core.Timeline.StageOf(r) != Stage.Done);

        private void RefreshHome()
        {
            UpdateHeader();
            var setup = SetupChecklist();
            SetupCard.Visibility = setup.All(s => s.Pill == PillTone.Green) ? Visibility.Collapsed : Visibility.Visible;
            SetupSteps.ItemsSource = setup;

            var fails = _lastPreflight?.Where(r => r.Status == CheckStatus.Fail).ToList() ?? new List<CheckResult>();
            HealthBanner.Visibility = fails.Count > 0 && SetupCard.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            HealthBannerText.Text = fails.Count == 0 ? "" : $"{fails.Count} domain check(s) failed: {fails[0].Name}: {fails[0].Detail}  (Settings ▸ Domain checks)";

            var runs = LoadRuns();
            var run = ActiveRun(runs);
            // With no update in progress, the latest pushed one (not closed or rolled back), so Roll back is one click away.
            var pushed = run != null ? null : runs.FirstOrDefault(r => !r.Hidden && r.Phase != RunPhase.Closed && r.Phase != RunPhase.RolledBack && Core.Timeline.StageOf(r) == Stage.Done);
            RunBanner.Visibility = run == null && pushed == null ? Visibility.Collapsed : Visibility.Visible;
            if (pushed != null)
            {
                RunBannerTitle.Text = Core.Timeline.QuarterTitle(pushed).Replace(" release", "") + " package in production";
                RunBannerDetail.Text = (pushed.PromotedUtc.HasValue ? "pushed " + pushed.PromotedUtc.Value.ToLocalTime().ToString("d MMM yyyy") + " · " : "") + "roll back and refresh policy from here";
                RunBannerButton.Content = "Open →";
                RunBannerButton.Tag = pushed.RunId;
            }
            if (run != null)
            {
                var stage = Core.Timeline.StageOf(run);
                var pkg = Core.Timeline.QuarterTitle(run).Replace(" release", "") + " package";
                if (stage == Stage.Prepare)
                {
                    RunBannerTitle.Text = pkg + " loaded";
                    RunBannerDetail.Text = _triage == null || _run?.RunId != run.RunId ? "not imported yet"
                        : $"{_triage.Count(t => t.Group == TriageGroup.Update)} updates · {_triage.Count(t => t.Group == TriageGroup.NewStig)} new STIGs available";
                    RunBannerButton.Content = "Review package →";
                }
                else if (stage == Stage.Review || stage == Stage.Pilot && run.PilotStartedUtc == null)
                {
                    RunBannerTitle.Text = pkg + " imported";
                    RunBannerDetail.Text = $"{run.Items.Count(i => i.NewGpoId != null)} GPOs · compare with site GPOs, then pilot";
                    RunBannerButton.Content = "Compare →";
                }
                else
                {
                    RunBannerTitle.Text = pkg + " in pilot";
                    RunBannerDetail.Text = PilotDayText(run) + (run.Problems.Count > 0 ? $" · {run.Problems.Count} problem(s) logged" : " · no problems logged");
                    RunBannerButton.Content = "Open pilot →";
                }
                RunBannerButton.Tag = run.RunId;
            }

            var a = _analysis;
            var rows = new List<DisaGpoRow>();
            if (Cfg != null)
            {
                foreach (var m in Cfg.Mappings)
                {
                    var s = a?.DisaGpos.FirstOrDefault(d => d.MappingKey == m.Key);
                    var row = new DisaGpoRow
                    {
                        Mapping = m, Summary = s, Name = ShortGpo(m.NameTemplate.Replace("{Version}", "").Trim()),
                        Version = s?.Version?.ToString() ?? "—",
                        LinkedOn = s != null ? s.LinkedOnText : a == null ? "" : a.NotInProduction.TryGetValue(m.Key, out var why) ? why : "not in production",
                        Overlaps = s?.Overlaps ?? 0,
                        Pill2Text = s == null ? null : s.Overridden.ToString(), Pill2 = s == null ? PillTone.None : s.Overridden > 0 ? PillTone.Red : PillTone.Grey,
                    };
                    var newer = _triage?.FirstOrDefault(t => t.Group == TriageGroup.Update && t.Candidate.Mapping == m);
                    var inRun = run?.Items.FirstOrDefault(i => i.MappingKey == m.Key && i.NewGpoId != null);
                    if (inRun != null) { row.PillText = inRun.Version + (run.PilotStartedUtc != null ? " in pilot" : " imported"); row.Pill = PillTone.Blue; }
                    else if (newer != null) { row.PillText = newer.VersionText + " available"; row.Pill = PillTone.Blue; }
                    else if (_triage != null && s != null) { row.PillText = "Up to date"; row.Pill = PillTone.Green; }
                    rows.Add(row);
                }
            }
            DisaGrid.ItemsSource = rows.OrderByDescending(r => r.Summary != null).ThenBy(r => r.Name).ToList();
            DisaCount.Text = rows.Count == 0 ? "" : rows.Count + " mapped";
            DisaEmpty.Visibility = a == null ? Visibility.Visible : Visibility.Collapsed;
            DisaEmpty.Text = Engine == null ? "Not connected." : "Reading the GPOs ...";

            var sites = a?.SiteGpos.Select(SiteRowFor).ToList() ?? new List<SiteGpoRow>();
            HomeSiteGrid.ItemsSource = sites.Take(12).ToList();
            SiteCount.Text = a == null ? "" : sites.Count + " found";
            var quiet = sites.Skip(12).Count();
            SiteMore.Text = quiet > 0 ? $"+ {quiet} more" + (sites.Skip(12).All(s => s.Overlaps == 0) ? " with no overlap" : "") : "";
        }

        private static SiteGpoRow SiteRowFor(SiteGpoSummary s) => new SiteGpoRow
        {
            Summary = s,
            PillText = s.Overridden > 0 ? $"{s.Overridden} setting{(s.Overridden == 1 ? "" : "s")}" : "none",
            Pill = s.Overridden > 0 ? PillTone.Red : PillTone.Grey,
        };

        private List<FactRow> SetupChecklist()
        {
            FactRow Step(int n, bool done, string name, string detail) => new FactRow { Name = name, Detail = detail, PillText = done ? "✓" : n.ToString(), Pill = done ? PillTone.Green : PillTone.Grey };
            var cfg = Cfg;
            bool hasConfig = cfg != null && _session.ConfigValid;
            bool connected = Engine != null;
            bool mapped = hasConfig && cfg.Mappings.Count > 0;
            bool checks = _lastPreflight != null && _lastPreflight.All(r => r.Status != CheckStatus.Fail);
            return new List<FactRow>
            {
                Step(1, hasConfig, "Domain and working folder", hasConfig ? cfg.Domain + " · " + cfg.WorkingFolder : "Not set up yet"),
                Step(2, connected, "Connect to the domain", connected ? "DC " + _session.Directory?.Server : "Needs the GroupPolicy and ActiveDirectory modules"),
                Step(3, mapped, "DISA STIGs in use", mapped ? cfg.Mappings.Count + " mapped to OUs" : "Pick the DISA GPOs you use and where they are linked"),
                Step(4, checks, "Domain checks", _lastPreflight == null ? "Not run" : checks ? "Passed" : _lastPreflight.Count(r => r.Status == CheckStatus.Fail) + " failed"),
            };
        }

        private void HealthBanner_Click(object sender, RoutedEventArgs e) => ShowView(SettingsView);

        private static string PilotDayText(RunState run)
        {
            if (run?.PilotStartedUtc == null) return "pilot not started";
            var day = (int)Math.Floor((DateTime.UtcNow - run.PilotStartedUtc.Value).TotalDays) + 1;
            return $"day {day}";
        }

        private void ContinueRun_Click(object sender, RoutedEventArgs e)
        {
            if (RunBannerButton.Tag is string id) OpenRun(id);
        }

        private void DisaGrid_DoubleClick(object sender, RoutedEventArgs e)
        {
            if (DisaGrid.SelectedItem is DisaGpoRow r) OpenStig(r.Mapping);
        }

        private void HomeSiteGrid_DoubleClick(object sender, RoutedEventArgs e)
        {
            if (HomeSiteGrid.SelectedItem is SiteGpoRow r) { ShowView(SiteView); SelectSite(r.Summary.Id); }
        }

        // ================================================================ settings

        private void RefreshSettings()
        {
            var c = Cfg;
            var facts = new List<FactRow>();
            if (c == null) facts.Add(new FactRow { Name = "Configuration", Detail = "Not set up. Run the setup wizard." });
            else
            {
                facts.Add(new FactRow { Name = "Domain", Detail = c.Domain + "  (DC " + (_session.Directory?.Server ?? c.TargetDC) + ")" });
                facts.Add(new FactRow { Name = "DISA GPOs", Detail = $"Names starting with \"{c.DisaGpoPrefix}\", and every version of a STIG in use" });
                facts.Add(new FactRow { Name = "Site GPOs", Detail = "Every other GPO linked in the domain. Their link order is never changed; a new DISA version takes its previous version's place." });
                facts.Add(new FactRow { Name = "Exception GPOs", Detail = $"Site GPOs whose comment starts with \"{c.ExceptionTag}\" (the only GPOs that may be Enforced)" + (c.ExceptionGpos.Count > 0 ? ": " + string.Join(", ", c.ExceptionGpos) : "") });
                facts.Add(new FactRow { Name = "Pilot", Detail = $"{c.SoakDays} days" + (string.IsNullOrEmpty(c.PilotGroup) ? "" : $" · pilot group {c.PilotGroup} where a STIG has no pilot OU") });
                facts.Add(new FactRow { Name = "Scan results before push", Detail = c.RequireScanGate ? "Required" : "Optional" });
                facts.Add(new FactRow { Name = "Working folder", Detail = c.WorkingFolder });
                facts.Add(new FactRow { Name = "Central Store", Detail = c.EffectiveCentralStorePath + " · " + c.Language });
            }
            SettingsFacts.ItemsSource = facts;
            MappingsGrid.ItemsSource = c?.Mappings.Select(m => new MappingVm
            {
                Name = m.NameTemplate, Prod = string.Join(", ", m.ProdTargets.Select(AppConfig.FriendlyOu)),
                Pilot = m.PilotTargets.Count > 0 ? string.Join(", ", m.PilotTargets.Select(AppConfig.FriendlyOu)) : string.IsNullOrEmpty(c.PilotGroup) ? "—" : "group " + c.PilotGroup,
                Match = m.Match,
            }).ToList();
            PreflightGrid.ItemsSource = _lastPreflight?.Select(r => new CheckVm(r)).ToList();
        }

        private void Preflight_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEngine()) return;
            bool dcdiag = DcDiagCheck.IsChecked == true && !_session.IsDemo;
            RunOp("Running checks", () => _session.Preflight(dcdiag), r => { _lastPreflight = r; RefreshSettings(); });
        }

        private void Setup_Click(object sender, RoutedEventArgs e) => OpenSetup();

        /// <summary>Opens the setup wizard (pre-filled from the current config, if any) and reloads on save.</summary>
        public void OpenSetup()
        {
            if (IsBusy) return;
            var path = _session.IsDemo ? Path.Combine(Path.GetDirectoryName(_session.ConfigPath), "config.setup-demo.json") : _session.ConfigPath;
            var wizard = new SetupWindow(this, path, _session.ConfigValid ? Cfg : null, _session.IsDemo ? _session.Directory : null, _session.IsDemo);
            if (wizard.ShowDialog() != true) return;
            AddLog(LogLevel.Success, "Config saved: " + wizard.SavedPath);
            if (_session.IsDemo) { MessageBox.Show(this, "Demo: config written to " + wizard.SavedPath + " (not used).", Title); return; }
            _session.LoadConfig();
            Connect();
        }

        private void OpenConfig_Click(object sender, RoutedEventArgs e)
        {
            if (File.Exists(_session.ConfigPath)) Process.Start("notepad.exe", "\"" + _session.ConfigPath + "\"");
        }

        private void OpenWorking_Click(object sender, RoutedEventArgs e) => Open(Cfg?.WorkingFolder);

        private void BackupAll_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEngine()) return;
            RunOp("Backing up all GPOs", () => Engine.BackupEverything(m => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = m))), dir =>
            {
                var w = new NoticeWindow(this, "Backup complete",
                    "Backed up every GPO to:\n" + dir + "\n\nlinks.csv in the same folder records every OU's link order, and whether each link is enabled and enforced.\n\n" +
                    "To restore a GPO: GPMC > Restore from Backup, or Restore-GPO.", "Open folder");
                w.ShowDialog();
                if (w.Chosen) Open(dir);
            });
        }

        // ================================================================ change log

        private List<ChangeLogRow> _changes = new List<ChangeLogRow>();
        private string _logKind;

        private void LoadChangeLog()
        {
            if (Cfg == null) return;
            LogPathText.Text = "From the append-only audit log " + Cfg.AuditLogPath;
            try { _changes = ChangeLog.From(new AuditLog(Cfg.AuditLogPath, _session.User).ReadAll()); }
            catch (Exception ex) { AddLog(LogLevel.Error, ex.Message); _changes = new List<ChangeLogRow>(); }
            LogKinds.Children.Clear();
            foreach (var k in new[] { (string)null }.Concat(_changes.Select(c => c.Kind).Distinct().OrderBy(x => x)))
            {
                var n = k == null ? _changes.Count : _changes.Count(c => c.Kind == k);
                var rb = new RadioButton { Style = (Style)FindResource("Seg"), GroupName = "logkind", Content = (k ?? "All") + " · " + n, Tag = k, IsChecked = k == _logKind };
                rb.Checked += (s, e) => { _logKind = (string)((RadioButton)s).Tag; ApplyLogFilter(); };
                LogKinds.Children.Add(rb);
            }
            ApplyLogFilter();
        }

        private IEnumerable<ChangeLogRow> FilteredChanges()
        {
            var q = (LogSearch.Text ?? "").Trim();
            return _changes.Where(c => (_logKind == null || c.Kind == _logKind) &&
                (q.Length == 0 || new[] { c.What, c.Where, c.User, c.Detail }.Any(x => x != null && x.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)));
        }

        private void ApplyLogFilter() => ChangeGrid.ItemsSource = FilteredChanges().Select(c => new ChangeVm(c)).ToList();
        private void LogFilter_Changed(object sender, TextChangedEventArgs e) => ApplyLogFilter();

        private void LogExport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"stig-gpo-changes-{DateTime.Now:yyyyMMdd}.csv" };
            if (dlg.ShowDialog(this) != true) return;
            File.WriteAllText(dlg.FileName, ChangeLog.ToCsv(FilteredChanges()), new System.Text.UTF8Encoding(true));
            AddLog(LogLevel.Success, "Exported " + dlg.FileName);
        }

        // ================================================================ central store

        private List<StoreTemplate> _templates = new List<StoreTemplate>();

        private void LoadStore()
        {
            if (Cfg == null || Engine == null) return;
            var path = Cfg.EffectiveCentralStorePath;
            RunOp("Reading the Central Store", () => Engine.ListTemplates(), list =>
            {
                _templates = list;
                StorePathText.Text = $"{path} · {list.Count} templates · {Cfg.Language}";
                StoreAll.Content = "All · " + list.Count;
                StoreDisa.Content = "DISA · " + list.Count(t => t.Category == "DISA");
                StoreCustom.Content = "Custom · " + list.Count(t => t.Category == "Custom");
                StoreOther.Content = "Windows/other · " + list.Count(t => t.Category != "DISA" && t.Category != "Custom");
                var backups = Directory.Exists(Cfg.BackupsFolder) ? Directory.GetFiles(Cfg.BackupsFolder, "PolicyDefinitions-*.zip").Length : 0;
                StoreBackupsButton.Content = $"Backups ({backups})";
                StoreFilter_Changed(null, null);
            });
        }

        private void StoreFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (StoreGrid == null) return;
            IEnumerable<StoreTemplate> q = _templates;
            if (StoreDisa.IsChecked == true) q = q.Where(t => t.Category == "DISA");
            else if (StoreCustom.IsChecked == true) q = q.Where(t => t.Category == "Custom");
            else if (StoreOther.IsChecked == true) q = q.Where(t => t.Category != "DISA" && t.Category != "Custom");
            StoreGrid.ItemsSource = q.OrderBy(t => t.Category == "Custom" ? 0 : t.Category == "DISA" ? 1 : 2).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Select(t => new StoreVm(t)).ToList();
        }

        private void StoreOpen_Click(object sender, RoutedEventArgs e) => Open(Cfg?.EffectiveCentralStorePath);
        private void StoreBackups_Click(object sender, RoutedEventArgs e) => Open(Cfg?.BackupsFolder);

        private void AddTemplates_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEngine()) return;
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "ADMX templates (*.zip;*.admx)|*.zip;*.admx|All files|*.*", Title = "Select a zip of ADMX/ADML templates (or one .admx in a folder with its en-US\\*.adml)" };
            if (dlg.ShowDialog(this) != true) return;
            var path = dlg.FileName.EndsWith(".admx", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dlg.FileName) : dlg.FileName;
            var warnings = new List<string>();
            RunOp("Comparing templates", () => Engine.CompareTemplates(path, warnings), items =>
            {
                var w = new AddTemplatesWindow(this, Path.GetFileName(dlg.FileName), items, warnings) { WindowStartupLocation = WindowStartupLocation.CenterOwner };
                if (w.ShowDialog() != true) return;
                RunOp("Adding templates", () => Engine.ExecuteAddTemplates(items, w.SourceLabel), () => { Engine.ReloadAdmx(); LoadStore(); });
            });
        }
    }
}
