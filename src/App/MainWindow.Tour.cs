using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>/screenshots: walks the demo through a whole update and saves a PNG of every page.</summary>
    public partial class MainWindow
    {
        public async Task<int> RunScreenshotTour(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                // The build machine's screen is smaller than the capture: lay the content out at 1440x920 from the start
                // (the window clips it on screen; the PNG is rendered from the content).
                if (Content is FrameworkElement content) { content.Width = 1440; content.Height = 920; content.HorizontalAlignment = HorizontalAlignment.Left; content.VerticalAlignment = VerticalAlignment.Top; }
                foreach (var g in FindChildren<DataGrid>(this)) { g.EnableRowVirtualization = false; g.EnableColumnVirtualization = false; }
                await WaitIdle(() => _lastPreflight != null && _analysis != null);
                ShowView(HomeView);
                await Shot(folder, "01-home");

                // Import: the package is read; tick Chrome (a new STIG) and place it.
                var active = ActiveRun(LoadRuns());
                OpenRun(active.RunId);
                await WaitIdle(() => ImportView.Visibility == Visibility.Visible && _triage != null);
                var chrome = _newVms.FirstOrDefault(v => v.Name.IndexOf("Chrome", StringComparison.OrdinalIgnoreCase) >= 0);
                if (chrome != null) { chrome.ProdTargets = Cfg.Mappings.First().ProdTargets.Take(1).ToList(); chrome.PilotTargets = Cfg.Mappings.First().PilotTargets.ToList(); chrome.Selected = true; chrome.Refresh(); }
                await Shot(folder, "02-import-package");

                // Import (what ImportGo does, without the confirm dialog).
                var run = _run;
                var selected = _updateVms.Concat(_newVms).Where(v => v.Selected).ToList();
                foreach (var v in selected.Where(v => v.Row.Group == TriageGroup.NewStig))
                    PackageTriage.Adopt(v.Row, PackageTriage.NewMapping(v.Row, Cfg, v.ProdTargets, v.PilotTargets), Cfg);
                var store = _storeItems.ToList();
                await Task.Run(() =>
                {
                    if (store.Any(i => i.WillCopy)) Engine.ExecuteCentralStore(run, store); else Engine.MarkCentralStoreCurrent(run);
                    Engine.ExecuteImport(run, selected.Select(v => v.Row.Candidate).ToList());
                    Engine.Review(run);
                });
                _compare = null;
                OpenRun(run.RunId);
                await WaitIdle(() => _compare != null && ComparePanel.Visibility == Visibility.Visible);
                await Shot(folder, "03-compare");

                // Fix dialog for the first overridden setting.
                var over = AllCompareRows().FirstOrDefault(r => r.Outcome == Outcome.OverriddenByDisa) ?? AllCompareRows().FirstOrDefault(r => r.Outcome == Outcome.DefaultWins)
                           ?? AllCompareRows().FirstOrDefault(r => r.Outcome == Outcome.Check) ?? AllCompareRows().FirstOrDefault();
                if (over != null)
                {
                    var target = over.Targets.FirstOrDefault();
                    var winners = await Task.Run(() => target == null ? new List<LinkInfo>() : Engine.WinningSiteGpos(target));
                    var siteLinks = over.SiteGpoId == null ? new List<string>() : _session.Directory.GetGpoLinkLocations(over.SiteGpoId).Where(l => l.Enabled).Select(l => AppConfig.SomToDn(l.SomPath)).ToList();
                    var fix = new FixWindow(this, over, target, winners, siteLinks, null) { WindowStartupLocation = WindowStartupLocation.Manual, Left = Left + 300, Top = Top + 120 };
                    fix.Show(); await Settle();
                    Save(fix, Path.Combine(folder, "04-fix-overridden.png"));
                    fix.Close();
                }

                // Pilot, day 4, one problem logged.
                var items = Engine.PilotableItems(_run);
                await Task.Run(() => Engine.ExecutePilot(_run, items));
                _run = Engine.Store.Load(run.RunId);
                _run.PilotStartedUtc = DateTime.UtcNow.AddDays(-3).AddHours(-1);
                Engine.Store.Save(_run);
                var cause = AllCompareRows().FirstOrDefault(r => r.Outcome == Outcome.DisaOnly && r.DisaChange == ChangeKind.Added);
                Engine.LogProblem(_run, "Mapped drives slow to open on two pilot servers", cause?.Setting, cause?.DisaGpoName);
                _run = Engine.Store.Load(run.RunId);
                EnterStep(Step.Pilot);
                await WaitIdle(() => PilotPanel.Visibility == Visibility.Visible);
                await Task.Delay(400);
                await Shot(folder, "05-pilot");

                // Push confirmation (type PUSH).
                var promote = Engine.PromotableItems(_run);
                var plan = await Task.Run(() => Engine.PlanPromote(_run, promote));
                var dlg = new ConfirmWindow(this, plan) { Width = 1000, Height = 720, WindowStartupLocation = WindowStartupLocation.Manual, Left = Left + 60, Top = Top + 40 };
                dlg.Show(); await Settle();
                Save(dlg, Path.Combine(folder, "06-push.png"));
                dlg.Close();

                // Done.
                await Task.Run(() => Engine.ExecutePromote(_run, "PUSH", promote, dcBackupConfirmed: true));
                _run = Engine.Store.Load(run.RunId);
                EnterStep(Step.Push);
                await WaitIdle();
                await Shot(folder, "07-done");

                // Site GPOs.
                _analysis = null;
                Analyze();
                await WaitIdle(() => _analysis != null);
                ShowView(SiteView);
                await WaitIdle();
                var firstSite = (SiteGrid.ItemsSource as List<SiteGpoRow>)?.FirstOrDefault();
                if (firstSite != null) SiteGrid.SelectedItem = firstSite;
                await WaitIdle();
                await Shot(folder, "08-site-gpos");

                // Conflicts.
                ShowView(ConflictsView);
                await WaitIdle(() => _conflicts != null);
                CfAll.IsChecked = true;
                await Shot(folder, "18-conflicts");

                // DISA GPO detail.
                OpenStig(Cfg.Mappings.First());
                await WaitIdle();
                await Shot(folder, "09-stig-detail");

                ShowView(LogView); await WaitIdle(); await Shot(folder, "10-change-log");
                ShowView(SettingsView); await WaitIdle(); await Shot(folder, "11-settings");
                ShowView(StoreView); await WaitIdle(); await Shot(folder, "12-central-store");

                // Add templates (in-house ADMX files in a zip).
                var zip = DemoData.CustomTemplatesZip();
                var warnings = new List<string>();
                var tItems = await Task.Run(() => Engine.CompareTemplates(zip, warnings));
                var add = new AddTemplatesWindow(this, Path.GetFileName(zip), tItems, warnings) { WindowStartupLocation = WindowStartupLocation.Manual, Left = Left + 200, Top = Top + 100 };
                add.Show(); await Settle();
                Save(add, Path.Combine(folder, "13-add-templates.png"));
                add.Close();

                var wizard = new SetupWindow(this, Path.Combine(Path.GetTempPath(), "StigGpoManager-demo", "config.setup-demo.json"), null, _session.Directory, demo: true)
                    { WindowStartupLocation = WindowStartupLocation.Manual, Left = Left + 40, Top = Top + 30 };
                wizard.Show();
                for (int t = 0; t < 100 && wizard.IsDetecting; t++) await Task.Delay(200);
                if (_run?.Package?.ZipPath != null) await wizard.LoadPackageFile(_run.Package.ZipPath);
                for (int page = 0; page < 4; page++)
                {
                    wizard.Pages.SelectedIndex = page;
                    await Settle();
                    Save(wizard, Path.Combine(folder, $"{14 + page:00}-setup-{page + 1}.png"));
                }
                wizard.Close();
                return 0;
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString());
                return 1;
            }
        }

        private static IEnumerable<T> FindChildren<T>(DependencyObject root) where T : DependencyObject
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is T t) yield return t;
                foreach (var c in FindChildren<T>(child)) yield return c;
            }
        }

        private static IEnumerable<T> VisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                if (c is T t) yield return t;
                foreach (var x in VisualChildren<T>(c)) yield return x;
            }
        }

        private async Task WaitIdle(Func<bool> condition = null)
        {
            var deadline = DateTime.UtcNow.AddSeconds(90);
            int idle = 0;
            while (DateTime.UtcNow < deadline && idle < 3)
            {
                await Task.Delay(200);
                idle = !IsBusy && (condition == null || condition()) ? idle + 1 : 0;
            }
            await Settle();
        }

        private async Task Settle()
        {
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await Task.Delay(300);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        private async Task Shot(string folder, string name)
        {
            await Settle();
            Save(this, Path.Combine(folder, name + ".png"));
        }

        /// <summary>Renders a window at a fixed size (independent of the build machine's screen) to PNG.</summary>
        private static void Save(Window window, string path)
        {
            window.UpdateLayout();
            var root = (FrameworkElement)window.Content;
            bool main = window is MainWindow;
            int w = main ? 1440 : (int)Math.Ceiling(root.ActualWidth), h = main ? 920 : (int)Math.Ceiling(root.ActualHeight);
            if (main)
            {
                root.Measure(new Size(w, h)); root.Arrange(new Rect(0, 0, w, h));
                // Star-sized DataGrid columns keep the widths of the (smaller) real window; recompute them at this size.
                // (No UpdateLayout here: it would lay the window out at its real size again.)
                foreach (var g in VisualChildren<System.Windows.Controls.DataGrid>(root))
                {
                    foreach (var c in g.Columns.Where(c => c.Width.IsStar).ToList())
                    {
                        var star = c.Width;
                        c.Width = new System.Windows.Controls.DataGridLength(1, System.Windows.Controls.DataGridLengthUnitType.Pixel);
                        c.Width = star;
                    }
                    g.InvalidateMeasure();
                }
                for (int pass = 0; pass < 2; pass++)
                {
                    root.InvalidateMeasure();
                    root.Measure(new Size(w, h)); root.Arrange(new Rect(0, 0, w, h));
                }
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen()) dc.DrawRectangle(window.Background ?? Brushes.White, null, new Rect(0, 0, w, h));
            bmp.Render(bg);
            bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = File.Create(path)) enc.Save(fs);
            root.InvalidateMeasure();
            window.UpdateLayout();
        }
    }
}
