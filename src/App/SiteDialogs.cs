using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>Small code-built dialogs in the app's style (white card, title, footer buttons).</summary>
    public abstract class SimpleDialog : Window
    {
        protected readonly StackPanel Body = new StackPanel();
        protected readonly Button Ok;

        protected SimpleDialog(Window owner, string title, string okText, double width = 720)
        {
            Owner = owner;
            Title = title;
            Width = width; SizeToContent = SizeToContent.Height; MaxHeight = 860;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize;
            FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
            Background = (Brush)Application.Current.TryFindResource("AppBackground") ?? Brushes.WhiteSmoke;
            var card = new Border { Style = (Style)Application.Current.TryFindResource("CardBorder"), Margin = new Thickness(14), Padding = new Thickness(18) };
            var root = new DockPanel();
            root.Children.Add(Dock(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap }, System.Windows.Controls.Dock.Top));
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var cancel = new Button { Content = "Cancel", IsCancel = true };
            Ok = new Button { Content = okText, Style = (Style)Application.Current.TryFindResource("PrimaryButton"), Margin = new Thickness(0), IsDefault = true };
            Ok.Click += (s, e) => { if (Validate()) DialogResult = true; };
            footer.Children.Add(cancel); footer.Children.Add(Ok);
            root.Children.Add(Dock(footer, System.Windows.Controls.Dock.Bottom));
            root.Children.Add(new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            card.Child = root;
            Content = card;
        }

        protected virtual bool Validate() => true;

        protected static T Dock<T>(T el, Dock d) where T : UIElement { DockPanel.SetDock(el, d); return el; }

        protected static TextBlock Muted(string text) => new TextBlock { Text = text, Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };

        protected static Grid Facts(params (string label, string value)[] rows)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            int r = 0;
            foreach (var (label, value) in rows)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var l = new TextBlock { Text = label, Foreground = Brushes.DimGray, Margin = new Thickness(0, 2, 0, 2) };
                var v = new TextBlock { Text = string.IsNullOrEmpty(value) ? "—" : value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
                Grid.SetRow(l, r); Grid.SetRow(v, r); Grid.SetColumn(v, 1);
                g.Children.Add(l); g.Children.Add(v);
                r++;
            }
            return g;
        }
    }

    /// <summary>A message with buttons that say what they do (instead of Yes / No).</summary>
    public sealed class NoticeWindow : Window
    {
        public bool Chosen { get; private set; }

        public NoticeWindow(Window owner, string title, string text, string actionText, string closeText = "Close")
        {
            Owner = owner; Title = title; Width = 560; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize;
            FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
            var root = new StackPanel { Margin = new Thickness(18) };
            root.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var action = new Button { Content = actionText, Style = (Style)Application.Current.TryFindResource("PrimaryButton") };
            action.Click += (s, e) => { Chosen = true; Close(); };
            var close = new Button { Content = closeText, IsCancel = true, IsDefault = true, Margin = new Thickness(0) };
            close.Click += (s, e) => Close();
            buttons.Children.Add(action); buttons.Children.Add(close);
            root.Children.Add(buttons);
            Content = root;
        }
    }

    public enum FixKind { LinkAbove, Enforce, Write, Leave, TagException, DefaultLast }

    public sealed class FixChoice
    {
        public FixKind Kind { get; set; }
        public WriteValueMode Mode { get; set; }
        public string TargetGpoId { get; set; }
        public string TargetGpoName { get; set; }
        public string SourceGpoId { get; set; }
        public string Container { get; set; }
        public string Note { get; set; }
        public string CcbRecord { get; set; }
    }

    /// <summary>How to settle one overlap between a DISA GPO and a site GPO.</summary>
    public sealed class FixWindow : SimpleDialog
    {
        private readonly List<(RadioButton rb, Func<FixChoice> make)> _options = new List<(RadioButton, Func<FixChoice>)>();
        private readonly TextBox _note = new TextBox { Margin = new Thickness(26, 2, 0, 0) };
        public FixChoice Choice { get; private set; }

        private readonly TextBox _ccb = new TextBox { Margin = new Thickness(26, 2, 0, 0), ToolTip = "CCB record (number or reference)" };

        public FixWindow(Window owner, OverlapRow row, string target, List<LinkInfo> winners, List<string> siteLinkedOn, string previousDisaGpoId,
                         bool siteIsException = false, string exceptionTag = "EXCEPTION:")
            : base(owner, "Fix: " + row.Setting, "Continue...")
        {
            var (pill, _) = PillRow.MachinesGet(row.Outcome, row.MissingEntries.Count);
            Body.Children.Add(Facts(
                ("DISA", CompareVm.Plain(row.DisaValue)), ("Site", CompareVm.Plain(row.SiteValue)), ("Site GPO", row.SiteGpoName), ("DISA GPO", row.DisaGpoName),
                ("Where", row.TargetsText), ("Machines get", pill + (string.IsNullOrEmpty(row.Why) ? "" : "  ·  " + row.Why)),
                ("Missing", row.MissingEntries.Count > 0 ? string.Join(", ", row.MissingEntries) : null)));

            var winnersOther = winners.Where(w => row.SiteGpoId == null || !LinkOrdering.SameGpo(w.GpoId, row.SiteGpoId)).ToList();
            var combo = new ComboBox { ItemsSource = winners, DisplayMemberPath = nameof(LinkInfo.GpoName), Margin = new Thickness(26, 4, 0, 4), MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
            combo.SelectedItem = winnersOther.FirstOrDefault() ?? winners.FirstOrDefault();

            switch (row.Outcome)
            {
                case Outcome.OverriddenByDisa:
                    // In this order: link order, a site GPO on that OU, an exception GPO with a CCB record. Enforced only for an exception.
                    Add($"1. Link order: link {row.SiteGpoName} on {AppConfig.FriendlyOu(target)}, above the DISA GPOs",
                        "Every setting in the site GPO then wins there, not only this one.",
                        () => new FixChoice { Kind = FixKind.LinkAbove, Container = target }, row.SiteGpoId != null && target != null);
                    AddWithCombo($"2. Put the setting in a site GPO linked on {AppConfig.FriendlyOu(target)} above the DISA GPOs",
                        winners.Count == 0 ? "No site GPO is linked above the DISA GPOs there. Link one first (option 1 or GPMC)." : "The tool copies the setting into the GPO you pick (it is backed up first).",
                        combo, () => WriteChoice(WriteValueMode.KeepSiteValue, combo, null), winners.Count > 0);
                    if (!siteIsException)
                    {
                        Add($"3. Make {row.SiteGpoName} an exception GPO, with its CCB record",
                            $"Its comment gets \"{exceptionTag} <CCB record>\". Its settings that differ from DISA become approved deviations (ISSM exception / POA&M for the SCAP checks). It may then be Enforced.",
                            () => new FixChoice { Kind = FixKind.TagException, CcbRecord = _ccb.Text }, row.SiteGpoId != null);
                        Body.Children.Add(_ccb);
                    }
                    var enforceOn = NearestLink(siteLinkedOn, target);
                    Add($"{(siteIsException ? "3" : "4")}. Enforce the link of {row.SiteGpoName}" + (enforceOn != null ? " on " + AppConfig.FriendlyOu(enforceOn) : ""),
                        siteIsException ? "Approved exception: the next window lists every setting that would change and asks you to type ENFORCE."
                                        : $"Only exception GPOs ({exceptionTag}) may be Enforced.",
                        () => new FixChoice { Kind = FixKind.Enforce, Container = enforceOn }, siteIsException && row.SiteGpoId != null && enforceOn != null);
                    break;
                case Outcome.DefaultWins:
                    var on = NearestLink(siteLinkedOn, target);
                    Add($"Remove Enforced from {row.SiteGpoName} and put it last" + (on != null ? " on " + AppConfig.FriendlyOu(on) : ""),
                        "Default GPOs must always lose to the DISA GPOs on their OU.",
                        () => new FixChoice { Kind = FixKind.DefaultLast, Container = on }, on != null);
                    break;
                case Outcome.ExpectedDisa:
                    Body.Children.Add(Muted("Expected: DISA beats this GPO here, as intended. Nothing to fix."));
                    break;
                case Outcome.Check:
                    Add($"Add DISA's missing entries to {row.SiteGpoName}",
                        "The site list keeps its own entries and gets " + string.Join(", ", row.MissingEntries) + ".",
                        () => new FixChoice { Kind = FixKind.Write, Mode = WriteValueMode.AddMissingDisaEntries, TargetGpoId = row.SiteGpoId, TargetGpoName = row.SiteGpoName }, row.SiteGpoId != null);
                    break;
                case Outcome.SiteApplies:
                    Add($"Use DISA's value in {row.SiteGpoName}", "Writes DISA's value into the site GPO, so both agree.",
                        () => new FixChoice { Kind = FixKind.Write, Mode = WriteValueMode.UseDisaValue, TargetGpoId = row.SiteGpoId, TargetGpoName = row.SiteGpoName }, row.SiteGpoId != null);
                    break;
                case Outcome.DisaOnly:
                    if (previousDisaGpoId != null)
                        AddWithCombo($"Keep the value machines have today (from the previous DISA version) in a site GPO",
                            winners.Count == 0 ? "No site GPO is linked above the DISA GPOs there. Link one first." : "The tool copies the previous version's setting into the GPO you pick.",
                            combo, () => WriteChoice(WriteValueMode.KeepSiteValue, combo, previousDisaGpoId), winners.Count > 0);
                    else Body.Children.Add(Muted("Only DISA sets this. To keep another value, set it in a site GPO above the DISA GPOs."));
                    break;
                default:
                    Body.Children.Add(Muted("Both set the same value. Nothing to fix."));
                    break;
            }
            Add("Leave it as it is", row.Outcome == Outcome.OverriddenByDisa ? "Machines keep getting DISA's value. The decision is recorded in the change log." : "Recorded in the change log.",
                () => new FixChoice { Kind = FixKind.Leave, Note = _note.Text }, true);
            Body.Children.Add(_note);
            _note.ToolTip = "Note (optional)";
            var first = _options.FirstOrDefault(o => o.rb.IsEnabled);
            if (first.rb != null) first.rb.IsChecked = true;
        }

        /// <summary>The GPO's link that applies to <paramref name="target"/>: on it, else on the nearest parent.</summary>
        private static string NearestLink(IEnumerable<string> linkedOn, string target) =>
            target == null ? null : linkedOn.Where(s => AppConfig.DnEquals(s, target) || AppConfig.NormalizeDn(target).EndsWith("," + AppConfig.NormalizeDn(s), StringComparison.OrdinalIgnoreCase))
                                            .OrderByDescending(s => AppConfig.NormalizeDn(s).Split(',').Length).FirstOrDefault();

        private FixChoice WriteChoice(WriteValueMode mode, ComboBox combo, string sourceId)
        {
            var w = combo.SelectedItem as LinkInfo;
            return w == null ? null : new FixChoice { Kind = FixKind.Write, Mode = mode, TargetGpoId = w.GpoId, TargetGpoName = w.GpoName, SourceGpoId = sourceId };
        }

        private RadioButton Add(string text, string hint, Func<FixChoice> make, bool enabled)
        {
            var rb = new RadioButton { GroupName = "fix", IsEnabled = enabled, Margin = new Thickness(0, 6, 0, 0), Content = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap } };
            Body.Children.Add(rb);
            Body.Children.Add(new TextBlock { Text = hint, Foreground = Brushes.DimGray, Margin = new Thickness(26, 0, 0, 2), TextWrapping = TextWrapping.Wrap, Opacity = enabled ? 1 : 0.6 });
            _options.Add((rb, make));
            return rb;
        }

        private void AddWithCombo(string text, string hint, ComboBox combo, Func<FixChoice> make, bool enabled)
        {
            Add(text, hint, make, enabled);
            if (enabled) Body.Children.Add(combo);
        }

        protected override bool Validate()
        {
            var o = _options.FirstOrDefault(x => x.rb.IsChecked == true);
            if (o.rb == null) return false;
            Choice = o.make();
            if (Choice == null) { MessageBox.Show(this, "Pick the GPO to write into.", Title); return false; }
            if (Choice.Kind == FixKind.TagException && string.IsNullOrWhiteSpace(Choice.CcbRecord)) { MessageBox.Show(this, "Enter the CCB record (number or reference).", Title); return false; }
            return true;
        }
    }

    /// <summary>Picks production (and optional pilot) OUs for a new STIG.</summary>
    public sealed class StigOuWindow : SimpleDialog
    {
        private sealed class OuVm { public string Dn { get; set; } public string Name { get; set; } public bool Prod { get; set; } public bool Pilot { get; set; } }
        private readonly List<OuVm> _rows;
        public List<string> Production => _rows.Where(r => r.Prod).Select(r => r.Dn).ToList();
        public List<string> Pilot => _rows.Where(r => r.Pilot).Select(r => r.Dn).ToList();

        public StigOuWindow(Window owner, string stig, List<string> ous, List<string> prod, List<string> pilot)
            : base(owner, "Where should " + stig + " go?", "OK", 760)
        {
            Body.Children.Add(Muted("Production OUs get the GPO when you push. Pilot OUs get it first, for the pilot. It is linked below your site GPOs."));
            _rows = ous.Select(o => new OuVm
            {
                Dn = o, Name = AppConfig.FriendlyOu(o),
                Prod = prod.Any(p => AppConfig.DnEquals(p, o)), Pilot = pilot.Any(p => AppConfig.DnEquals(p, o)),
            }).ToList();
            var filter = new TextBox { Margin = new Thickness(0, 0, 0, 4), ToolTip = "Filter" };
            var grid = new DataGrid { Height = 420, ItemsSource = _rows };
            grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Production", Binding = new Binding("Prod") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = 90 });
            grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Pilot", Binding = new Binding("Pilot") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = 60 });
            grid.Columns.Add(new DataGridTextColumn { Header = "OU", Binding = new Binding("Name"), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            filter.TextChanged += (s, e) => grid.ItemsSource = _rows.Where(r => r.Name.IndexOf(filter.Text, StringComparison.OrdinalIgnoreCase) >= 0 || r.Prod || r.Pilot).ToList();
            Body.Children.Add(filter);
            Body.Children.Add(grid);
        }

        protected override bool Validate()
        {
            if (Production.Count == 0) { MessageBox.Show(this, "Tick at least one production OU.", Title); return false; }
            if (Production.Any(p => Pilot.Any(q => AppConfig.DnEquals(p, q)))) { MessageBox.Show(this, "An OU cannot be both production and pilot.", Title); return false; }
            return true;
        }
    }

    /// <summary>Templates of a zip (or a DISA package) against the Central Store.</summary>
    public sealed class AddTemplatesWindow : SimpleDialog
    {
        private readonly TextBox _label;
        public string SourceLabel => string.IsNullOrWhiteSpace(_label?.Text) ? "Custom" : _label.Text.Trim();

        public AddTemplatesWindow(Window owner, string source, List<CentralStoreItem> items, List<string> warnings, bool packageMode = false)
            : base(owner, packageMode ? "Templates in " + source : "Add templates from " + source, packageMode ? "Close" : "Add to Central Store", 900)
        {
            int add = items.Count(i => i.Status == CentralStoreStatus.New), upd = items.Count(i => i.Status == CentralStoreStatus.Updated), newer = items.Count(i => i.Status == CentralStoreStatus.SkippedStoreNewer);
            Body.Children.Add(Muted($"{add} to add · {upd} to update · {items.Count(i => i.Status == CentralStoreStatus.Unchanged)} the same · {newer} where the store is newer (kept unless ticked). " +
                                    (packageMode ? "Copied when you import." : "The Central Store is backed up first. No GPO is changed.")));
            foreach (var w in warnings ?? new List<string>()) Body.Children.Add(new TextBlock { Text = "! " + w, Foreground = Brushes.SaddleBrown, TextWrapping = TextWrapping.Wrap });
            var grid = new DataGrid { MaxHeight = 460, ItemsSource = items.OrderBy(i => i.Status == CentralStoreStatus.Unchanged ? 1 : 0).ThenBy(i => i.Source.RelativeTarget).Select(i => new TemplateAddVm(i)).ToList() };
            grid.Columns.Add(new DataGridTextColumn { Header = "File", Binding = new Binding("File"), IsReadOnly = true, Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "Store revision", Binding = new Binding("Store"), IsReadOnly = true, Width = 110 });
            grid.Columns.Add(new DataGridTextColumn { Header = packageMode ? "Package revision" : "Zip revision", Binding = new Binding("Zip"), IsReadOnly = true, Width = 120 });
            grid.Columns.Add(new DataGridTemplateColumn { Header = "Action", CellTemplate = (DataTemplate)owner.FindResource("PillCell"), Width = 110 });
            grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Replace newer", Binding = new Binding("Item.OverrideDowngrade") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = 110 });
            Body.Children.Add(grid);
            if (!packageMode)
            {
                Body.Children.Add(new TextBlock { Text = "Source (shown in the Central Store's From column)", Foreground = Brushes.DimGray, Margin = new Thickness(0, 10, 0, 2) });
                _label = new TextBox { Text = System.IO.Path.GetFileNameWithoutExtension(source) };
                Body.Children.Add(_label);
                Ok.IsEnabled = items.Any(i => i.Status != CentralStoreStatus.Unchanged);
            }
        }

        protected override bool Validate() => _label == null || true;
    }

    /// <summary>Pilot scan findings; blocking ones can be accepted as exceptions.</summary>
    public sealed class FindingsWindow : SimpleDialog
    {
        private readonly DataGrid _grid;
        public List<FindingRow> ToAdd { get; private set; } = new List<FindingRow>();

        public FindingsWindow(Window owner, List<FindingRow> rows) : base(owner, "Pilot scan findings", "Accept selected...", 1000)
        {
            Body.Children.Add(Muted("Open findings block the push unless they are accepted exceptions. Select blocking findings to accept them (a justification is required)."));
            _grid = new DataGrid { ItemsSource = rows, MaxHeight = 480, IsReadOnly = true };
            foreach (var (h, p, w) in new[] { ("Result", "Result", 1.0), ("Host", "Host", 1.0), ("V-ID", "VulnId", 0.8), ("Finding", "Title", 3.0), ("Exception", "Exception", 1.4) })
                _grid.Columns.Add(new DataGridTextColumn { Header = h, Binding = new Binding(p), Width = new DataGridLength(w, DataGridLengthUnitType.Star) });
            Body.Children.Add(_grid);
        }

        protected override bool Validate()
        {
            ToAdd = _grid.SelectedItems.OfType<FindingRow>().Where(r => r.Entry == null).ToList();
            if (ToAdd.Count == 0) { MessageBox.Show(this, "Select one or more blocking findings.", Title); return false; }
            return true;
        }
    }
}
