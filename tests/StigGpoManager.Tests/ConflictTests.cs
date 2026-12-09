using System.Collections.Generic;
using System.Linq;
using StigGpoManager.Core;
using Xunit;

namespace StigGpoManager.Tests
{
    /// <summary>The domain from the 12/09 report, with placeholder names.</summary>
    public class ConflictTests
    {
        private const string Root = "DC=lab,DC=test";
        private const string Servers = "OU=Servers,DC=lab,DC=test";
        private const string Dcs = "OU=Domain Controllers,DC=lab,DC=test";
        private const string Win11 = "OU=Win11,DC=lab,DC=test";
        private const string Lsa = @"MACHINE\System\CurrentControlSet\Control\Lsa\RestrictAnonymous";
        private const string LapsCat = "System/LAPS";
        private const string Sam = @"MACHINE\System\CurrentControlSet\Control\Lsa\RestrictAnonymousSAM";

        private static string R(string n, params string[] items) => TestData.Report(n, items);

        private sealed class Domain
        {
            public InMemoryDirectory Ad = new InMemoryDirectory();
            public AppConfig Cfg = TestData.Config("/tmp/w", "/tmp/cs");
            public Dictionary<string, string> Id = new Dictionary<string, string>();
            public string Add(string name, string report = null, string comment = null)
            {
                var id = Ad.AddGpo(name, report);
                Ad.Gpos[id].Description = comment;
                Id[name] = id;
                return id;
            }
            public ConflictReport Analyze() => ConflictAnalyzer.Analyze(Cfg, Ad, new SettingsCache(Ad, null));
        }

        private static Domain Build()
        {
            var d = new Domain();
            foreach (var c in new[] { Servers, Dcs, Win11 }) d.Ad.Containers.Add(c);
            // Domain root: exception (enforced), LAPS baseline, Smartscreen (enforced, NOT tagged), DISA, Windows Update below DISA, Default last.
            var banner = d.Add("SITE - ALL - Logon Banner", R("b", TestData.SecOption(Lsa, 0, "Restrict anonymous")), "EXCEPTION: CCB-12 banner text");
            var laps = d.Add("SITE - ALL - LAPS", R("l", TestData.Policy(LapsCat, "Configure authorized password decryptors", "Enabled")));
            var smart = d.Add("SITE - ALL - Smartscreen", R("s", TestData.UserRight("SeDenyNetworkLogonRight", "BUILTIN\\Guests")));
            var defender = d.Add("DoD Microsoft Defender Antivirus STIG Computer v2r10", R("d", TestData.UserRight("SeDenyNetworkLogonRight", "BUILTIN\\Guests", "NT AUTHORITY\\Local account")));
            var wu = d.Add("SITE - ALL - Windows Update");
            var ddp = d.Add("Default Domain Policy", R("ddp", TestData.Account("MinimumPasswordLength", 14)));
            foreach (var id in new[] { banner, laps, smart, defender, wu, ddp }) d.Ad.Link(Root, id);
            d.Ad.SetLinkEnforced(banner, Root, true);
            d.Ad.SetLinkEnforced(smart, Root, true);
            // Servers: an OU site GPO (LAPS decryptor override) and the DISA MS GPO above an OU site GPO that should correct it.
            var access = d.Add("SITE - Servers - Access", R("a", TestData.Policy(LapsCat, "Configure authorized password decryptors", "Disabled")));
            var ms = d.Add("DoD WinSvr2025 MS STIG Comp v1r4", R("ms", TestData.SecOption(Lsa, 1, "Restrict anonymous"), TestData.SecOption(Sam, 1, "Restrict anonymous SAM"), TestData.Account("MinimumPasswordLength", 14)));
            var srvFix = d.Add("SITE - Servers - Lsa", R("f", TestData.SecOption(Sam, 0, "Restrict anonymous SAM")));
            d.Ad.Link(Servers, access); d.Ad.Link(Servers, ms); d.Ad.Link(Servers, srvFix);
            // Domain Controllers: Default DC Policy enforced, beating DISA.
            var ddcp = d.Add("Default Domain Controllers Policy", R("ddcp", TestData.SecOption(Sam, 0, "Restrict anonymous SAM")));
            var dc = d.Add("DoD WinSvr2025 DC STIG Comp v1r4", R("dc", TestData.SecOption(Sam, 1, "Restrict anonymous SAM")));
            d.Ad.Link(Dcs, dc); d.Ad.Link(Dcs, ddcp); d.Ad.SetLinkEnforced(ddcp, Dcs, true);
            return d;
        }

        [Fact]
        public void ConflictsAreSortedIntoTypes()
        {
            var r = Build().Analyze();
            Conflict Find(string winner, string loser) => r.Conflicts.Single(c => c.Winner.GpoName == winner && c.Loser.GpoName == loser);

            // Expected: DISA beats the Default GPO on its OU; an OU site GPO beats the root baseline (both named).
            var lapsOverride = Find("SITE - Servers - Access", "SITE - ALL - LAPS");
            Assert.Equal(ConflictType.ExpectedOuWins, lapsOverride.Type);
            Assert.Contains("SITE - Servers - Access", lapsOverride.Note); Assert.Contains("SITE - ALL - LAPS", lapsOverride.Note);

            // Problem: an OU site GPO meant to correct DISA loses to it; fixes never use Enforced.
            var p = Find("DoD WinSvr2025 MS STIG Comp v1r4", "SITE - Servers - Lsa");
            Assert.Equal(ConflictType.Problem, p.Type);
            Assert.Equal(3, p.Fixes.Count);
            Assert.StartsWith("1. Link order", p.Fixes[0]);
            Assert.DoesNotContain(p.Fixes, f => f.IndexOf("Enforce", System.StringComparison.OrdinalIgnoreCase) >= 0);

            // Problem: the Default DC policy (enforced) beats DISA.
            Assert.Equal(ConflictType.Problem, Find("Default Domain Controllers Policy", "DoD WinSvr2025 DC STIG Comp v1r4").Type);

            // Approved deviation: the tagged exception beats DISA.
            var dev = Find("SITE - ALL - Logon Banner", "DoD WinSvr2025 MS STIG Comp v1r4");
            Assert.Equal(ConflictType.ApprovedDeviation, dev.Type);
            Assert.Contains("POA&M", dev.Note);

            // Undocumented: an untagged, enforced GPO replaces DISA's user rights list.
            var smart = Find("SITE - ALL - Smartscreen", "DoD Microsoft Defender Antivirus STIG Computer v2r10");
            Assert.Equal(ConflictType.Undocumented, smart.Type);
            Assert.True(smart.Weaker);

            // Problems first.
            Assert.Equal(ConflictType.Problem, r.Conflicts[0].Type);
        }

        [Fact]
        public void EnforcedLinksAudit()
        {
            var r = Build().Analyze();
            Assert.Equal(3, r.EnforcedLinks.Count);
            Assert.True(r.EnforcedLinks.Single(e => e.GpoName == "SITE - ALL - Logon Banner").Approved);
            Assert.False(r.EnforcedLinks.Single(e => e.GpoName == "SITE - ALL - Smartscreen").Approved);
            var ddcp = r.EnforcedLinks.Single(e => e.GpoName == "Default Domain Controllers Policy");
            Assert.False(ddcp.Approved);
            Assert.Contains("must never be Enforced", ddcp.Note);
        }

        [Fact]
        public void LinkOrderAndTags()
        {
            var d = Build();
            d.Cfg.ExceptionGpos.AddRange(new[] { "SITE - ALL - Logon Banner", "SITE - ALL - Smartscreen", "SITE - Missing" });
            var r = d.Analyze();
            Assert.Contains(r.LinkOrder, i => i.GpoName == "SITE - ALL - Windows Update" && i.Container == Root);
            Assert.Contains(r.LinkOrder, i => i.GpoName == "SITE - Servers - Lsa" && i.Container == Servers);
            Assert.DoesNotContain(r.LinkOrder, i => i.GpoName == "Default Domain Policy");      // Default last: in order
            Assert.Contains(r.TagIssues, t => t.Contains("SITE - ALL - Smartscreen") && t.Contains("EXCEPTION:"));
            Assert.Contains(r.TagIssues, t => t.Contains("SITE - Missing") && t.Contains("does not exist"));
            Assert.DoesNotContain(r.TagIssues, t => t.Contains("Logon Banner"));
        }

        [Fact]
        public void CompareShowsExpectedDisaWinsGreyAndDefaultWinsRed()
        {
            var d = Build();
            d.Cfg.Mappings.Add(new GpoMapping { Match = "Domain Controller", NameTemplate = "DoD WinSvr2025 DC STIG Comp {Version}", ProdTargets = { Dcs } });
            var a = SiteAnalyzer.AnalyzeCurrent(d.Cfg, d.Ad, new SettingsCache(d.Ad, null));
            Assert.Contains(a.Rows, r => r.SiteGpoName == "Default Domain Controllers Policy" && r.Outcome == Outcome.DefaultWins);
            // On the Servers OU, the root LAPS GPO losing to DISA would be expected; here the domain-root banner is an exception and wins.
            var ms = a.Rows.Where(r => r.DisaGpoName.StartsWith("DoD WinSvr2025 MS")).ToList();
            Assert.DoesNotContain(ms, r => r.Outcome == Outcome.OverriddenByDisa && r.SiteGpoName == "SITE - ALL - LAPS");
        }

        [Fact]
        public void EnforceIsGuardedAndShowsWhatItChanges()
        {
            using (var tmp = new TempDir())
            {
                var d = Build();
                d.Cfg = TestData.Config(tmp.Sub("work"), tmp.Sub("cs"));
                var e = new StigEngine(d.Cfg, d.Ad, new AuditLog(d.Cfg.AuditLogPath, "LAB\\admin"), new RunStore(d.Cfg.RunsFolder), "LAB\\admin");

                // The Default GPOs are never enforced.
                var p = e.PlanEnforceSite(d.Id["Default Domain Policy"], "Default Domain Policy", Root);
                Assert.False(p.CanExecute);
                Assert.Contains(p.Blockers, b => b.Contains("must always lose"));

                // An untagged GPO is refused, but the plan still shows what would flip.
                var fix = d.Id["SITE - Servers - Lsa"];
                p = e.PlanEnforceSite(fix, "SITE - Servers - Lsa", Servers);
                Assert.False(p.CanExecute);
                Assert.Contains(p.Blockers, b => b.Contains("EXCEPTION:"));
                Assert.Contains(p.Changes, c => c.Kind == "FLAG" && c.Description.Contains("DISA GPO loses"));

                // Tagged with a CCB record, it may be enforced; the weaker value is an approved deviation.
                var tag = e.PlanTagException(fix, "SITE - Servers - Lsa", "CCB-2026-31");
                Assert.True(tag.CanExecute);
                e.ExecuteTagException(fix, "SITE - Servers - Lsa", "CCB-2026-31");
                Assert.StartsWith("EXCEPTION: CCB-2026-31", d.Ad.Gpos[fix].Description);
                p = e.PlanEnforceSite(fix, "SITE - Servers - Lsa", Servers);
                Assert.True(p.CanExecute, p.ToText());
                Assert.Equal("ENFORCE", p.ConfirmationWord);
                Assert.Contains(p.Changes, c => c.Kind == "Deviation" && c.Description.Contains("approved deviation"));
                Assert.Contains(p.Warnings, w => w.Contains("POA&M"));
                Assert.Contains(ChangeLog.From(e.Audit.ReadAll()), r => r.What.StartsWith("Marked as exception GPO"));
            }
        }

        [Fact]
        public void WeakerValues()
        {
            GpoSetting S(string key, string value) => new GpoSetting { Key = key, Value = value };
            Assert.True(ConflictAnalyzer.IsWeaker(S("Computer|Security|Account|Password/MinimumPasswordLength", "SettingNumber=12"), S("Computer|Security|Account|Password/MinimumPasswordLength", "SettingNumber=14"), false));
            Assert.False(ConflictAnalyzer.IsWeaker(S("Computer|Security|Account|Password/MinimumPasswordLength", "SettingNumber=15"), S("Computer|Security|Account|Password/MinimumPasswordLength", "SettingNumber=14"), false));
            Assert.True(ConflictAnalyzer.IsWeaker(S("x|LAPS", "PasswordLength=10; PasswordAgeDays=30"), S("x|LAPS", "PasswordLength=15; PasswordAgeDays=30"), false));
            Assert.True(ConflictAnalyzer.IsWeaker(S("x|LAPS", "PasswordLength=15; PasswordAgeDays=60"), S("x|LAPS", "PasswordLength=15; PasswordAgeDays=30"), false));
            Assert.True(ConflictAnalyzer.IsWeaker(S("k", "Warn"), S("k", "Warn and prevent bypass"), currentIsDisa: true));
            var deny = new GpoSetting { Key = "Computer|Security|UserRightsAssignment|SeDenyNetworkLogonRight", MemberIds = new List<string> { "S-1-5-32-546" }, Value = "a" };
            var stig = new GpoSetting { Key = "Computer|Security|UserRightsAssignment|SeDenyNetworkLogonRight", MemberIds = new List<string> { "S-1-5-32-546", "S-1-5-113" }, Value = "b" };
            Assert.True(ConflictAnalyzer.IsWeaker(deny, stig, false));
            Assert.True(ConflictAnalyzer.IsWeaker(deny, stig, currentIsDisa: true));
            Assert.False(ConflictAnalyzer.IsWeaker(stig, deny, currentIsDisa: true)); // a deny list with every STIG entry and more is not weaker
        }
    }
}
