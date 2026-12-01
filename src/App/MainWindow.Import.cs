using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>Import page: read DISA's zip, split it into updates and new STIGs, import what is ticked.</summary>
    public partial class MainWindow
    {
        private RunState _run;
        private PackageScanResult _scan;
        private List<TriageRow> _triage;
        private List<TriageVm> _updateVms = new List<TriageVm>(), _newVms = new List<TriageVm>();
        private List<CentralStoreItem> _storeItems = new List<CentralStoreItem>();
        /// <summary>GPO names in AD (null = not read).</summary>
        private List<string> _gposInAd;

        private void ImportPackage_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEngine()) return;
            var active = ActiveRun(LoadRuns());
            if (active != null && Core.Timeline.StageOf(active) == Stage.Prepare) { OpenRun(active.RunId); return; }
            if (active != null &&
                MessageBox.Show(this, $"The {Core.Timeline.QuarterTitle(active)} update is still in progress ({active.StatusText(Cfg.SoakDays, DateTime.UtcNow)}).\n\nStart another one anyway? The one in progress stays as it is.",
                                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _run = null; _scan = null; _triage = null; _storeItems = new List<CentralStoreItem>();
            ShowImport();
            BrowseZip_Click(null, null);
        }

        private void ShowImport()
        {
            ShowView(ImportView);
            var p = _run?.Package;
            PkgName.Text = p == null ? "Import DISA package" : Path.GetFileName(p.ZipPath ?? p.Name);
            ExpectedHashRow.Visibility = _run == null ? Visibility.Visible : Visibility.Collapsed;
            HashPill.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
            if (p != null)
            {
                HashPillText.Text = p.HashMatches == true ? "Hash matches" : p.HashMatches == false ? "HASH DOES NOT MATCH" : "No expected hash given";
                HashPill.Background = p.HashMatches == true ? Tone.GreenBg : p.HashMatches == false ? Tone.RedBg : Tone.GreyBg;
                HashPillText.Foreground = p.HashMatches == true ? Tone.GreenFg : p.HashMatches == false ? Tone.RedFg : Tone.GreyFg;
                var sha = p.Sha256 ?? "";
                PkgDetail.Text = $"SHA-256 {(sha.Length > 16 ? sha.Substring(0, 10) + "..." + sha.Substring(sha.Length - 6) : sha)} · {_scan?.Backups.Count ?? 0} GPOs · {_scan?.Templates.Count ?? 0} templates";
            }
            else PkgDetail.Text = "Drop the DISA zip here or click Browse. Reading it changes nothing.";
            UpdatesGrid.ItemsSource = _updateVms;
            NewGrid.ItemsSource = _newVms;
            var other = _triage?.Where(t => t.Group == TriageGroup.InUse || t.Group == TriageGroup.NotImported).Select(t => new TriageVm(t)).ToList() ?? new List<TriageVm>();
            NotImportedGrid.ItemsSource = other;
            NotImportedExpander.Header = $"Not imported · {other.Count}" + (other.Any(o => o.Row.Group == TriageGroup.InUse) ? $" ({other.Count(o => o.Row.Group == TriageGroup.InUse)} already in AD)" : "");
            NotImportedCard.Visibility = other.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var noUpdate = Cfg?.Mappings.Where(m => _triage != null && !_triage.Any(t => t.Candidate.Mapping == m)).Select(m => m.NameTemplate.Replace("{Version}", "").Trim()).ToList() ?? new List<string>();
            UpdatesCount.Text = _triage == null ? "" : $"{_updateVms.Count}" + (noUpdate.Count > 0 ? " · no update for " + string.Join(", ", noUpdate.Take(3)) + (noUpdate.Count > 3 ? $" +{noUpdate.Count - 3}" : "") : "");
            NewCount.Text = _triage == null ? "" : _newVms.Count + " more in the package · tick one and choose where it goes";
            ImportSummaryUpdate();
        }

        private void ImportSummaryUpdate()
        {
            int n = _updateVms.Count(v => v.Selected) + _newVms.Count(v => v.Selected);
            int copy = _storeItems.Count(i => i.WillCopy);
            ImportSummary.Text = _run == null ? "" : $"{n} GPO(s) will be imported, not linked" + (copy > 0 ? $" · {copy} template file(s) added to the Central Store" : " · Central Store up to date");
            ImportGo.IsEnabled = n > 0;
        }

        private void Drop_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void ImportDrop_Drop(object sender, DragEventArgs e)
        {
            var zip = (e.Data.GetData(DataFormats.FileDrop) as string[])?.FirstOrDefault(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (zip == null) { MessageBox.Show(this, "Drop a .zip file.", Title); return; }
            LoadPackage(zip);
        }

        private void BrowseZip_Click(object sender, RoutedEventArgs e)
        {
            if (_run != null && Core.Timeline.StageOf(_run) == Stage.Prepare && _run.Package?.ZipPath != null)
            {
                if (MessageBox.Show(this, "Read a different package instead of this one?", Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                _run = null;
            }
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "DISA GPO package (*.zip)|*.zip", Title = "Select DISA's GPO package" };
            if (dlg.ShowDialog(this) == true) LoadPackage(dlg.FileName);
        }

        private void LoadPackage(string zip)
        {
            if (!RequireEngine()) return;
            if (_run != null && Core.Timeline.StageOf(_run) != Stage.Prepare) { MessageBox.Show(this, "This update already imported its package.", Title); return; }
            var expected = ExpectedHashBox.Text;
            RunOp("Reading the package", () =>
            {
                var run = Engine.CreateRun(zip, expected, out var scan);
                ReadGposInAd();
                return Tuple.Create(run, scan, Engine.CompareCentralStore(scan));
            }, t =>
            {
                _run = t.Item1; _scan = t.Item2; _storeItems = t.Item3;
                BuildTriage();
                ShowImport();
                if (_run.Package.HashMatches == false)
                    MessageBox.Show(this, "The package hash does NOT match the expected value. Do not continue unless this is resolved with your transfer record.", "Hash mismatch", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        }

        /// <summary>Runs on the background thread of the operation; logs (never hides) a failure.</summary>
        private void ReadGposInAd()
        {
            try { _gposInAd = _session.Directory?.GetAllGpos().Select(g => g.DisplayName).ToList(); }
            catch (Exception ex)
            {
                _gposInAd = null;
                Dispatcher.BeginInvoke(new Action(() => AddLog(LogLevel.Warning, "Could not list the GPOs in AD (Import still refuses a name that exists): " + ex.Message)));
            }
        }

        /// <summary>The active run's package triage for Home's "Package" column (background thread).</summary>
        private void LoadActiveRunPackage()
        {
            try
            {
                var run = ActiveRun(LoadRuns());
                if (run == null || (_run != null && _run.RunId == run.RunId && _triage != null)) return;
                var scan = Engine.RescanPackage(run);
                ReadGposInAd();
                Dispatcher.Invoke(() => { _run = run; _scan = scan; BuildTriage(); });
            }
            catch (Exception ex) { AddLog(LogLevel.Warning, "Package: " + ex.Message); }
        }

        private void BuildTriage()
        {
            if (_scan == null || Cfg == null) { _triage = null; _updateVms = new List<TriageVm>(); _newVms = new List<TriageVm>(); return; }
            var candidates = MappingResolver.Resolve(_scan.Backups, Cfg);
            MappingResolver.SkipAlreadyInAd(candidates, _gposInAd ?? new List<string>());
            _triage = PackageTriage.Triage(candidates, Cfg, _gposInAd ?? new List<string>());
            _updateVms = _triage.Where(t => t.Group == TriageGroup.Update).Select(t => new TriageVm(t)
            {
                Selected = true, ProdTargets = t.Candidate.Mapping.ProdTargets.ToList(),
            }).ToList();
            _newVms = _triage.Where(t => t.Group == TriageGroup.NewStig).Select(t => new TriageVm(t)).ToList();
            foreach (var v in _updateVms.Concat(_newVms)) v.SelectionChanged += () => { v.Row.Candidate.Skip = !v.Selected; ImportSummaryUpdate(); };
            foreach (var v in _updateVms) v.Row.Candidate.Skip = false;
        }

        private void NewStigOus_Click(object sender, RoutedEventArgs e)
        {
            if (!(NewGrid.SelectedItem is TriageVm vm)) { MessageBox.Show(this, "Select a STIG in Add new STIGs first.", Title); return; }
            List<string> ous;
            try { ous = _session.Directory.GetOrganizationalUnits(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); return; }
            ous.Insert(0, Cfg.DomainDn);
            var w = new StigOuWindow(this, vm.Name, ous, vm.ProdTargets, vm.PilotTargets);
            if (w.ShowDialog() != true) return;
            vm.ProdTargets = w.Production; vm.PilotTargets = w.Pilot;
            vm.Selected = vm.ProdTargets.Count > 0;
            vm.Refresh();
        }

        private void ImportTemplates_Click(object sender, RoutedEventArgs e)
        {
            if (_storeItems.Count == 0) { MessageBox.Show(this, "No templates in this package (or no package read yet).", Title); return; }
            new AddTemplatesWindow(this, _run?.Package?.Name ?? "package", _storeItems, null, packageMode: true).ShowDialog();
            ImportSummaryUpdate();
        }

        private void ImportGo_Click(object sender, RoutedEventArgs e)
        {
            if (_run == null || !RequireEngine()) return;
            var missing = _newVms.Where(v => v.Selected && v.ProdTargets.Count == 0).ToList();
            if (missing.Count > 0) { MessageBox.Show(this, "Choose where to link: " + string.Join(", ", missing.Select(m => m.Name)), Title); return; }
            var cfg = Cfg;
            var adopted = new List<(TriageVm vm, GpoMapping m)>();
            try
            {
                foreach (var v in _newVms.Where(v => v.Selected))
                {
                    var m = PackageTriage.NewMapping(v.Row, cfg, v.ProdTargets, v.PilotTargets);
                    PackageTriage.Adopt(v.Row, m, cfg);
                    adopted.Add((v, m));
                }
            }
            catch (Exception ex) { Undo(); MessageBox.Show(this, ex.Message, Title); return; }

            void Undo()
            {
                foreach (var (v, m) in adopted)
                {
                    cfg.Mappings.Remove(m);
                    v.Row.Candidate.Mapping = null; v.Row.Candidate.Skip = true; v.Row.Group = TriageGroup.NewStig;
                }
            }

            var run = _run;
            var selected = _updateVms.Concat(_newVms).Where(v => v.Selected).Select(v => v.Row.Candidate).ToList();
            var store = _storeItems.ToList();
            RunOp("Preparing: import", () =>
            {
                var plan = Engine.PlanImport(run, selected);
                plan.Title = $"Import {selected.Count} DISA GPO(s)" + (store.Any(i => i.WillCopy) ? " and update the Central Store" : "");
                foreach (var (v, m) in adopted)
                    plan.Changes.Insert(0, new PlannedChange { Kind = "New STIG", Target = "config.json", Description = $"Add {m.NameTemplate}: production {string.Join(", ", m.ProdTargets.Select(AppConfig.FriendlyOu))}" + (m.PilotTargets.Count > 0 ? "; pilot " + string.Join(", ", m.PilotTargets.Select(AppConfig.FriendlyOu)) : "") });
                var sp = Engine.PlanCentralStore(store);
                plan.Changes.InsertRange(0, sp.Changes);
                plan.Warnings.AddRange(sp.Warnings);
                if (store.Any(i => i.WillCopy)) plan.Blockers.AddRange(sp.Blockers);
                return plan;
            }, plan =>
            {
                var r = ConfirmWindow.Ask(this, plan);
                if (!r.Confirmed) { Undo(); AddLog(LogLevel.Info, "Import cancelled, nothing changed."); return; }
                RunOp("Importing", () =>
                {
                    if (adopted.Count > 0)
                    {
                        File.WriteAllText(_session.ConfigPath, ConfigWriter.ToJson(cfg), new System.Text.UTF8Encoding(false));
                        Engine.Audit.Write(run.RunId, "AddStig", _session.ConfigPath, "Success", null, "stigs=" + string.Join(", ", adopted.Select(a => a.m.NameTemplate)));
                    }
                    if (store.Any(i => i.WillCopy)) Engine.ExecuteCentralStore(run, store);
                    else Engine.MarkCentralStoreCurrent(run);
                    Engine.ExecuteImport(run, selected);
                    Engine.Review(run);
                }, () => OpenRun(run.RunId));
            });
        }
    }
}
