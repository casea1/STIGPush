using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>Colours used for pills (soft background, strong text).</summary>
    public static class Tone
    {
        public static readonly Brush RedBg = B(0xFE, 0xE2, 0xE2), RedFg = B(0xB9, 0x1C, 0x1C);
        public static readonly Brush AmberBg = B(0xFE, 0xF3, 0xC7), AmberFg = B(0xB4, 0x53, 0x09);
        public static readonly Brush BlueBg = B(0xDB, 0xEA, 0xFE), BlueFg = B(0x1D, 0x4E, 0xD8);
        public static readonly Brush GreenBg = B(0xDC, 0xFC, 0xE7), GreenFg = B(0x15, 0x80, 0x3D);
        public static readonly Brush GreyBg = B(0xF1, 0xF5, 0xF9), GreyFg = B(0x47, 0x55, 0x69);
        public static readonly Brush SolidGreen = B(0x16, 0xA3, 0x4A), SolidBlue = B(0x25, 0x63, 0xEB), Faint = B(0xF1, 0xF3, 0xF6), FaintInk = B(0x9C, 0xA3, 0xAF);
        private static Brush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    }

    public enum PillTone { None, Red, Amber, Blue, Green, Grey }

    /// <summary>A row that shows one or two pills (see PillCell / Pill2Cell in MainWindow.xaml).</summary>
    public abstract class PillRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Changed([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private string _pillText; private PillTone _pill;
        public string PillText { get => _pillText; set { _pillText = value; Changed(); Changed(nameof(PillVisible)); } }
        public PillTone Pill { get => _pill; set { _pill = value; Changed(nameof(PillBg)); Changed(nameof(PillFg)); Changed(nameof(PillVisible)); } }
        public Brush PillBg => Bg(Pill);
        public Brush PillFg => Fg(Pill);
        public Visibility PillVisible => Pill == PillTone.None || string.IsNullOrEmpty(PillText) ? Visibility.Collapsed : Visibility.Visible;

        public string Pill2Text { get; set; }
        public PillTone Pill2 { get; set; }
        public Brush Pill2Bg => Bg(Pill2);
        public Brush Pill2Fg => Fg(Pill2);
        public Visibility Pill2Visible => Pill2 == PillTone.None || string.IsNullOrEmpty(Pill2Text) ? Visibility.Collapsed : Visibility.Visible;

        public static Brush Bg(PillTone t) => t == PillTone.Red ? Tone.RedBg : t == PillTone.Amber ? Tone.AmberBg : t == PillTone.Blue ? Tone.BlueBg : t == PillTone.Green ? Tone.GreenBg : Tone.GreyBg;
        public static Brush Fg(PillTone t) => t == PillTone.Red ? Tone.RedFg : t == PillTone.Amber ? Tone.AmberFg : t == PillTone.Blue ? Tone.BlueFg : t == PillTone.Green ? Tone.GreenFg : Tone.GreyFg;

        public static (string text, PillTone tone) MachinesGet(Outcome o, int missing = 0)
        {
            switch (o)
            {
                case Outcome.OverriddenByDisa: return ("DISA value", PillTone.Red);
                case Outcome.Check: return ($"Site value · {missing} missing", PillTone.Amber);
                case Outcome.SiteApplies: return ("Site value", PillTone.Green);
                case Outcome.SameValue: return ("Same value", PillTone.Grey);
                case Outcome.ExpectedDisa: return ("DISA value (expected)", PillTone.Grey);
                case Outcome.DefaultWins: return ("Default GPO value", PillTone.Red);
                default: return ("DISA value", PillTone.Blue);
            }
        }
    }

    /// <summary>A step / fact / checklist line (Name + Detail, optional badge pill).</summary>
    public sealed class FactRow : PillRow
    {
        public string Name { get; set; }
        public string Detail { get; set; }
    }

    public sealed class DisaGpoRow : PillRow
    {
        public DisaGpoSummary Summary { get; set; }
        public GpoMapping Mapping { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string LinkedOn { get; set; }
        public int Overlaps { get; set; }
    }

    public sealed class SiteGpoRow : PillRow
    {
        public SiteGpoSummary Summary { get; set; }
        public string Name => Summary.Name;
        public string LinkedOn => Summary.LinkedOnText + (Summary.Enforced ? " (enforced)" : "");
        public int Overlaps => Summary.Overlaps;
    }

    /// <summary>One package GPO on the Import page.</summary>
    public sealed class TriageVm : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        public event Action SelectionChanged;
        public TriageRow Row { get; }
        public TriageVm(TriageRow row) { Row = row; }
        private bool _selected;
        public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected))); SelectionChanged?.Invoke(); } }
        public string Name => Row.Name;
        public string Now => Row.CurrentText;
        public string New => Row.VersionText;
        public string Why => Row.Reason ?? (Row.Group == TriageGroup.InUse ? "already in AD" : "");
        public List<string> ProdTargets { get; set; } = new List<string>();
        public List<string> PilotTargets { get; set; } = new List<string>();
        public string GpoName => Row.Candidate.ProposedName ?? (Row.NewTemplate != null && Row.Candidate.Version != null ? Row.NewTemplate.Replace("{Version}", Row.Candidate.Version.ToString()) : "");
        public string LinkedOn => ProdTargets.Count == 0 ? "choose OUs..." : string.Join(", ", ProdTargets.Select(AppConfig.FriendlyOu)) + (PilotTargets.Count > 0 ? "  (pilot " + string.Join(", ", PilotTargets.Select(AppConfig.FriendlyOu)) + ")" : "");
        public void Refresh() { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LinkedOn))); PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GpoName))); }
    }

    public sealed class CompareVm : PillRow
    {
        public OverlapRow Row { get; }
        public string Group { get; }
        public CompareVm(OverlapRow row, string group)
        {
            Row = row; Group = group;
            var (t, tone) = MachinesGet(row.Outcome, row.MissingEntries.Count);
            PillText = t; Pill = tone;
        }
        /// <summary>Last part of "Category/Sub/Policy name"; the full path is in SettingPath (tooltip / export).</summary>
        public string Setting => LastPart(Row.Setting);
        public string SettingPath => Row.Setting;
        public static string LastPart(string s) { if (string.IsNullOrEmpty(s)) return s; var i = s.LastIndexOf('/'); return i < 0 || i == s.Length - 1 ? s : s.Substring(i + 1); }
        public string Disa => Row.Outcome == Outcome.DisaOnly && Row.DisaChange == ChangeKind.Removed ? "(no longer set)" : Short(Row.DisaValue);
        public string Site => Row.Outcome == Outcome.DisaOnly ? (Row.DisaChange == ChangeKind.Changed ? "was " + Short(Row.SiteValue) : "—") : Short(Row.SiteValue);
        public string SiteGpo => Row.SiteGpoName ?? "—";
        public string Why => Row.Why + (Row.Targets.Count > 1 ? " (" + Row.Targets.Count + " OUs)" : "");
        private static string Short(string v)
        {
            v = Plain(v);
            return string.IsNullOrEmpty(v) ? "—" : v.Length > 80 ? v.Substring(0, 77) + "..." : v;
        }

        /// <summary>"State=Enabled" -> "Enabled", "SettingNumber=1" -> "1"; other values as they are.</summary>
        public static string Plain(string v)
        {
            if (string.IsNullOrEmpty(v)) return v;
            var m = System.Text.RegularExpressions.Regex.Match(v, @"^(State|SettingNumber|SettingString|SettingBoolean|Value)=([^;|]*)$");
            return m.Success ? m.Groups[2].Value : v.Replace("State=", "");
        }
    }

    public sealed class PilotLocationVm : PillRow
    {
        public string Location { get; set; }
        public string Machines { get; set; }
        public string Gpos { get; set; }
    }

    public sealed class CausedByVm
    {
        public string Setting { get; set; }
        public string Gpo { get; set; }
        public OverlapRow Row { get; set; }
    }

    public sealed class ProblemVm
    {
        public string Text { get; set; }
        public string Detail { get; set; }
    }

    public sealed class DoneVm : PillRow
    {
        public string Name { get; set; }
        public string Targets { get; set; }
        public string Previous { get; set; }
    }

    public sealed class SiteSettingVm : PillRow
    {
        public string Setting { get; set; }
        public string Value { get; set; }
        public string AlsoSetBy { get; set; }
        public OverlapRow Row { get; set; }
    }

    public sealed class VersionVm : PillRow
    {
        public string Version { get; set; }
        public string Name { get; set; }
        public string Created { get; set; }
        public GpoInfo Gpo { get; set; }
    }

    public sealed class ChangeVm : PillRow
    {
        public ChangeLogRow Row { get; }
        public ChangeVm(ChangeLogRow r) { Row = r; PillText = r.Failed ? "Failed" : "Done"; Pill = r.Failed ? PillTone.Red : PillTone.Green; }
        public string WhenText => Row.WhenText;
        public string User => Row.User;
        public string Kind => Row.Kind;
        public string What => Row.What;
        public string Where => Row.Where;
        public string Detail => Row.Detail;
    }

    public sealed class MappingVm
    {
        public string Name { get; set; }
        public string Prod { get; set; }
        public string Pilot { get; set; }
        public string Match { get; set; }
    }

    public sealed class CheckVm : PillRow
    {
        public string Name { get; set; }
        public string Detail { get; set; }
        public CheckVm(CheckResult r)
        {
            Name = r.Name; Detail = r.Detail;
            PillText = r.Status == CheckStatus.Pass ? "Pass" : r.Status == CheckStatus.Warning ? "Warning" : "Fail";
            Pill = r.Status == CheckStatus.Pass ? PillTone.Green : r.Status == CheckStatus.Warning ? PillTone.Amber : PillTone.Red;
        }
    }

    public sealed class StoreVm : PillRow
    {
        public StoreTemplate T { get; }
        public StoreVm(StoreTemplate t)
        {
            T = t;
            PillText = t.HasAdml ? "Current" : "ADML missing";
            Pill = t.HasAdml ? PillTone.Green : PillTone.Amber;
        }
        public string Name => T.Name;
        public string Source => T.Source;
        public string Revision => T.Revision ?? "—";
        public string Updated => T.LastWriteUtc.ToLocalTime().ToString("d MMM yyyy");
    }

    /// <summary>One file of a template zip in the Add templates dialog.</summary>
    public sealed class TemplateAddVm : PillRow
    {
        public CentralStoreItem Item { get; }
        public TemplateAddVm(CentralStoreItem i)
        {
            Item = i;
            switch (i.Status)
            {
                case CentralStoreStatus.New: PillText = "Add"; Pill = PillTone.Blue; break;
                case CentralStoreStatus.Updated: PillText = "Update"; Pill = PillTone.Green; break;
                case CentralStoreStatus.Unchanged: PillText = "Same"; Pill = PillTone.Grey; break;
                default: PillText = "Store newer"; Pill = PillTone.Amber; break;
            }
        }
        public string File => Item.Source.RelativeTarget;
        public string Store => Item.StoreRevision ?? (Item.Status == CentralStoreStatus.New ? "—" : "?");
        public string Zip => Item.PackageRevision ?? "?";
    }
}
