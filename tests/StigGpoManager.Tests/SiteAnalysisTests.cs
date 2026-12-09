using System.Collections.Generic;
using System.IO;
using System.Linq;
using StigGpoManager.Core;
using Xunit;

namespace StigGpoManager.Tests
{
    public class SiteAnalysisTests
    {
        private const string Root = "DC=lab,DC=test";
        private static readonly AppConfig Cfg = TestData.Config("/tmp/w", "/tmp/cs");

        private static string Rep(string name, params string[] items) => TestData.Report(name, items);

        private static (InMemoryDirectory dir, string disa, string site) Setup(bool siteOnProd, bool siteFirst = true)
        {
            var dir = new InMemoryDirectory();
            dir.Containers.Add(TestData.ProdOu); dir.Containers.Add(TestData.PilotOu); dir.Containers.Add(TestData.AdminOu); dir.Containers.Add("OU=Servers,DC=lab,DC=test");
            var disa = dir.AddGpo("DoD WinSvr2025 MS STIG Comp v1r3", Rep("d",
                TestData.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Administrators"),
                TestData.Account("MinimumPasswordAge", 1),
                TestData.Policy("System", "Turn off Autoplay", "Enabled")));
            var site = dir.AddGpo("SITE - Server Exceptions", Rep("s",
                TestData.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Remote Desktop Users"),
                TestData.Account("MinimumPasswordAge", 1)));
            if (siteOnProd)
            {
                if (siteFirst) { dir.Link(TestData.ProdOu, site); dir.Link(TestData.ProdOu, disa); }
                else { dir.Link(TestData.ProdOu, disa); dir.Link(TestData.ProdOu, site); }
            }
            else { dir.Link(TestData.ProdOu, disa); dir.Link("OU=Servers,DC=lab,DC=test", site); }
            dir.Link(TestData.AdminOu, disa);
            return (dir, disa, site);
        }

        private static SettingsCache Cache(InMemoryDirectory d) => new SettingsCache(d, null);

        [Fact]
        public void SiteAboveDisaOnSameOuApplies_AndMissingEntriesAreFlagged()
        {
            var (dir, _, _) = Setup(siteOnProd: true);
            var a = SiteAnalyzer.AnalyzeCurrent(Cfg, dir, Cache(dir));
            var site = Assert.Single(a.SiteGpos);
            Assert.Equal("SITE - Server Exceptions", site.Name);
            Assert.Equal(2, site.Overlaps);
            var right = a.Rows.Single(r => r.Key.Contains("SeRemoteInteractiveLogonRight"));
            Assert.Equal(Outcome.Check, right.Outcome);
            Assert.Contains("Administrators", string.Join(",", right.MissingEntries));
            Assert.Equal("Site value", right.MachinesGet);
            Assert.Equal(Outcome.SameValue, a.Rows.Single(r => r.Key.Contains("MinimumPasswordAge")).Outcome);
            Assert.Contains("above DISA", right.Why);
        }

        [Fact]
        public void SiteBelowDisaOnSameOuIsOverriddenByDisa()
        {
            var (dir, _, _) = Setup(siteOnProd: true, siteFirst: false);
            var a = SiteAnalyzer.AnalyzeCurrent(Cfg, dir, Cache(dir));
            var right = a.Rows.Single(r => r.Key.Contains("SeRemoteInteractiveLogonRight"));
            Assert.Equal(Outcome.OverriddenByDisa, right.Outcome);
            Assert.Equal("DISA value", right.MachinesGet);
            Assert.Equal(1, a.SiteGpos[0].Overridden);
            Assert.Equal(1, a.DisaGpos.Single().Overridden);
        }

        [Fact]
        public void SiteOnParentOuLosesToDisaOnChild_EnforcedLinkWins()
        {
            var (dir, _, site) = Setup(siteOnProd: false);
            var a = SiteAnalyzer.AnalyzeCurrent(Cfg, dir, Cache(dir));
            var right = a.Rows.Single(r => r.Key.Contains("SeRemoteInteractiveLogonRight"));
            Assert.Equal(Outcome.OverriddenByDisa, right.Outcome);

            dir.SetLinkEnforced(site, "OU=Servers,DC=lab,DC=test", true);
            a = SiteAnalyzer.AnalyzeCurrent(Cfg, dir, Cache(dir));
            right = a.Rows.Single(r => r.Key.Contains("SeRemoteInteractiveLogonRight"));
            Assert.Equal(Outcome.Check, right.Outcome);
            Assert.Equal("Site GPO link is enforced", right.Why);
        }

        [Fact]
        public void SiteOnChildOuBelowDisaTargetIsEvaluated()
        {
            var dir = new InMemoryDirectory();
            var child = "OU=Jump,OU=Server2025,OU=Servers,DC=lab,DC=test";
            dir.Containers.Add(TestData.ProdOu); dir.Containers.Add(child);
            var disa = dir.AddGpo("DoD WinSvr2025 MS STIG Comp v1r3", Rep("d", TestData.Account("MinimumPasswordAge", 1)));
            var site = dir.AddGpo("Jump hosts", Rep("s", TestData.Account("MinimumPasswordAge", 0)));
            dir.Link(TestData.ProdOu, disa); dir.Link(child, site);
            var a = SiteAnalyzer.AnalyzeCurrent(Cfg, dir, Cache(dir));
            var row = Assert.Single(a.Rows);
            Assert.Equal(Outcome.SiteApplies, row.Outcome);
            Assert.Equal("Jump hosts", row.SiteGpoName);
            Assert.Contains("below", row.Why);
            Assert.Equal(new[] { AppConfig.NormalizeDn(child) }, row.Targets);
        }

        [Fact]
        public void CandidateIsPlacedBelowSiteGposAndReportsDisaOnlyChanges()
        {
            var (dir, disa, _) = Setup(siteOnProd: true);
            var neu = dir.AddGpo("DoD WinSvr2025 MS STIG Comp v1r4", Rep("n",
                TestData.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Administrators"),
                TestData.Account("MinimumPasswordAge", 1),
                TestData.Policy("System", "Turn off Autoplay", "Disabled"),
                TestData.Account("PasswordHistorySize", 24)));
            var cache = Cache(dir);
            var prev = cache.Get(dir.Gpos[disa]);
            var rows = SiteAnalyzer.AnalyzeCandidate(Cfg, dir, cache, "m", dir.Gpos[neu], new[] { TestData.ProdOu }, new[] { disa }, prev);
            Assert.Equal(Outcome.Check, rows.Single(r => r.Key.Contains("SeRemoteInteractiveLogonRight")).Outcome);
            var added = rows.Single(r => r.Key.Contains("PasswordHistorySize"));
            Assert.Equal(Outcome.DisaOnly, added.Outcome);
            Assert.Equal(ChangeKind.Added, added.DisaChange);
            Assert.Equal(ChangeKind.Changed, rows.Single(r => r.Key.Contains("Autoplay")).DisaChange);
            Assert.DoesNotContain(rows, r => r.Key.Contains("MinimumPasswordAge") && r.Outcome == Outcome.DisaOnly);
        }

        [Fact]
        public void SimulateInsertsAfterSiteLinksAndBeforeParents()
        {
            LinkInfo L(string n, string t, bool enf = false) => new LinkInfo { GpoId = "{" + System.Guid.NewGuid() + "}", GpoName = n, Target = t, Enabled = true, Enforced = enf };
            var inh = new List<LinkInfo> { L("Enf", Root, true), L("SITE - A", TestData.ProdOu), L("DoD Old v1r3", TestData.ProdOu), L("Parent", "OU=Servers,DC=lab,DC=test") };
            var old = inh[2].GpoId;
            var sim = SiteAnalyzer.Simulate(inh, TestData.ProdOu, L("DoD Old v1r4", null), new[] { old }, Cfg);
            Assert.Equal(new[] { "Enf", "SITE - A", "DoD Old v1r4", "Parent" }, sim.Select(l => l.GpoName).ToArray());
            var empty = SiteAnalyzer.Simulate(new List<LinkInfo> { L("Enf", Root, true), L("Parent", Root) }, TestData.ProdOu, L("New", null), null, Cfg);
            Assert.Equal(new[] { "Enf", "New", "Parent" }, empty.Select(l => l.GpoName).ToArray());
        }

        [Fact]
        public void SettingsCacheReadsEachReportOnceAndPersists()
        {
            var (dir, disa, _) = Setup(siteOnProd: true);
            var folder = Path.Combine(Path.GetTempPath(), "sacache-" + System.Guid.NewGuid());
            try
            {
                var c = new SettingsCache(dir, folder);
                Assert.Equal(3, c.Get(dir.Gpos[disa]).Count);
                dir.Reports[LinkOrdering.NormalizeGuid(disa)] = "broken";
                Assert.Equal(3, new SettingsCache(dir, folder).Get(dir.Gpos[disa]).Count);
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        }

        [Fact]
        public void EnforcedLinkLowInTheDomainListBeatsADisaGpoOnTheChildOu()
        {
            // The real case: the logon banner is link 9 at the domain root, enforced; the DISA DC GPO is link 2 on the
            // Domain Controllers OU. Group Policy gives the banner precedence; link order numbers must not decide it.
            var dc = "OU=Domain Controllers,DC=lab,DC=test";
            LinkInfo L(string n, string t, int order, bool enf = false) => new LinkInfo { GpoId = "{" + System.Guid.NewGuid() + "}", GpoName = n, Target = t, Order = order, Enabled = true, Enforced = enf };
            var sorted = SiteAnalyzer.SortByPrecedence(new[]
            {
                L("DoD WinSvr 2025 DC STIG Comp v1r4", dc, 2), L("Default Domain Controllers Policy", dc, 1),
                L("Default Domain Policy", Root, 1), L("SITE - ALL - Logon Banner", Root, 9, enf: true), L("SITE - Enforced Too", dc, 3, enf: true),
            });
            Assert.Equal(new[] { "SITE - ALL - Logon Banner", "SITE - Enforced Too", "Default Domain Controllers Policy", "DoD WinSvr 2025 DC STIG Comp v1r4", "Default Domain Policy" },
                         sorted.Select(l => l.GpoName).ToArray());
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, sorted.Select(l => l.Order).ToArray());

            var dir = new InMemoryDirectory();
            dir.Containers.Add(dc);
            var disa = dir.AddGpo("DoD WinSvr 2025 DC STIG Comp v1r4", Rep("d", TestData.SecOption(@"MACHINE\Software\X\LegalNoticeCaption", 1, "Message title")));
            for (int i = 0; i < 8; i++) dir.Link(Root, dir.AddGpo("SITE - Filler " + i));
            var banner = dir.AddGpo("SITE - ALL - Logon Banner", Rep("b", TestData.SecOption(@"MACHINE\Software\X\LegalNoticeCaption", 2, "Message title")));
            dir.Link(Root, banner); dir.SetLinkEnforced(banner, Root, true);
            dir.Link(dc, dir.AddGpo("Default Domain Controllers Policy")); dir.Link(dc, disa);
            var cfg = TestData.Config("/tmp/w", "/tmp/cs");
            cfg.Mappings.Add(new GpoMapping { Match = "Domain Controller", NameTemplate = "DoD WinSvr 2025 DC STIG Comp {Version}", ProdTargets = { dc } });
            var row = SiteAnalyzer.AnalyzeCurrent(cfg, dir, new SettingsCache(dir, null)).Rows.Single(r => r.SiteGpoName == "SITE - ALL - Logon Banner");
            Assert.Equal(Outcome.SiteApplies, row.Outcome);
            Assert.Equal("Site GPO link is enforced", row.Why);
        }

        [Fact]
        public void SaysWhyAStigIsNotInProduction()
        {
            var cfg = TestData.Config("/tmp/w", "/tmp/cs");
            var m = cfg.Mappings[0]; // DoD WinSvr2025 MS STIG Comp {Version}: prod Server2025 + Admin servers, pilot OU
            var dir = new InMemoryDirectory();
            dir.Containers.Add("OU=Elsewhere,DC=lab,DC=test"); dir.Containers.Add(TestData.PilotOu);
            var links = new Dictionary<string, List<LinkInfo>>(System.StringComparer.OrdinalIgnoreCase);
            Assert.Contains("no GPO named like", SiteAnalyzer.WhyNotInProduction(m, dir.GetAllGpos(), links));
            var g = dir.AddGpo("DoD WinSvr2025 MS STIG Comp v1r4");
            Assert.Contains("not linked anywhere", SiteAnalyzer.WhyNotInProduction(m, dir.GetAllGpos(), links));
            dir.Link(TestData.PilotOu, g);
            Assert.StartsWith("pilot only", SiteAnalyzer.WhyNotInProduction(m, dir.GetAllGpos(), SiteAnalyzer.AllLinks(dir)));
            dir.Link("OU=Elsewhere,DC=lab,DC=test", g);
            Assert.Contains("Elsewhere, which is not one of its production OUs", SiteAnalyzer.WhyNotInProduction(m, dir.GetAllGpos(), SiteAnalyzer.AllLinks(dir)));
        }

        [Fact]
        public void DomainRootIsAContainer()
        {
            var dir = new InMemoryDirectory();
            Assert.True(dir.ContainerExists("DC=lab,DC=test"));
            Assert.False(dir.ContainerExists("OU=Nope,DC=lab,DC=test"));
        }

        [Fact]
        public void FriendlyOu()
        {
            Assert.Equal("Servers ▸ Server2025", AppConfig.FriendlyOu(TestData.ProdOu));
            Assert.Equal("Domain", AppConfig.FriendlyOu(Root));
        }
    }
}
