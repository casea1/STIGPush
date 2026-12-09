using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using StigGpoManager.Core;
using Xunit;

namespace StigGpoManager.Tests
{
    public class Phase2Tests
    {
        private static GpoBackupInfo B(string name) => new GpoBackupInfo { DisplayName = name, DetectedVersion = StigVersion.Detect(name, null), BackupId = "{" + System.Guid.NewGuid() + "}" };

        [Fact]
        public void TriageSplitsUpdatesNewStigsAndInUse()
        {
            var cfg = TestData.Config("/tmp/w", "/tmp/cs");
            var backups = new[]
            {
                B("DoD WinSvr 2025 Member Server STIG Computer v1r4"),
                B("DoD WinSvr 2025 Domain Controller STIG Computer v1r2"),
                B("DoD Google Chrome v2r9"),
                B("DoD Google Chrome v2r8"),
                B("DoD Microsoft Office 365 v3r1"),
            };
            var cands = MappingResolver.Resolve(backups, cfg);
            var inAd = new[] { "DoD WinSvr2025 MS STIG Comp v1r3", "DoD WinSvr2025 DC STIG Comp v1r2" };
            MappingResolver.SkipAlreadyInAd(cands, inAd);
            var rows = PackageTriage.Triage(cands, cfg, inAd);
            var ms = rows.Single(r => r.Name.Contains("Member"));
            Assert.Equal(TriageGroup.Update, ms.Group);
            Assert.Equal("v1r3", ms.CurrentText);
            Assert.Equal(TriageGroup.InUse, rows.Single(r => r.Name.Contains("Domain Controller")).Group);
            var chrome = rows.Single(r => r.Name.EndsWith("v2r9"));
            Assert.Equal(TriageGroup.NewStig, chrome.Group);
            Assert.True(chrome.Candidate.Skip);
            Assert.Equal("DoD Google Chrome {Version}", chrome.NewTemplate);
            Assert.Equal(TriageGroup.NotImported, rows.Single(r => r.Name.EndsWith("v2r8")).Group);

            var m = PackageTriage.NewMapping(chrome, cfg, new[] { TestData.ProdOu }, null);
            Assert.True(m.IsMatch(chrome.Name));
            Assert.Equal("v2r9", m.VersionOfName("DoD Google Chrome v2r9").ToString());
            PackageTriage.Adopt(chrome, m, cfg);
            Assert.False(chrome.Candidate.Skip);
            Assert.Equal("DoD Google Chrome v2r9", chrome.Candidate.ProposedName);
            Assert.Throws<System.InvalidOperationException>(() => PackageTriage.NewMapping(chrome, cfg, new[] { TestData.ProdOu }, null));
        }

        [Fact]
        public void TemplateForAddsPrefix()
        {
            var cfg = TestData.Config("/tmp/w", "/tmp/cs");
            Assert.Equal("DoD Adobe Acrobat Pro DC {Version}", PackageTriage.TemplateFor("Adobe Acrobat Pro DC v2r1", cfg));
            Assert.Null(PackageTriage.TemplateFor("No version here", cfg));
        }

        private static string Admx(string rev) => $"<?xml version=\"1.0\" encoding=\"utf-8\"?><policyDefinitions revision=\"{rev}\" schemaVersion=\"1.0\"><policies/></policyDefinitions>";
        private static string Adml(string rev) => $"<?xml version=\"1.0\" encoding=\"utf-8\"?><policyDefinitionResources revision=\"{rev}\" schemaVersion=\"1.0\"/>";

        [Fact]
        public void RevisionsDecideOverFileTimes()
        {
            Assert.Equal(CentralStoreStatus.Updated, CentralStore.Classify("a", new System.DateTime(2020, 1, 1), "b", new System.DateTime(2025, 1, 1), "1.10", "1.9"));
            Assert.Equal(CentralStoreStatus.SkippedStoreNewer, CentralStore.Classify("a", new System.DateTime(2025, 1, 1), "b", new System.DateTime(2020, 1, 1), "1.0", "2.0"));
            Assert.Equal(CentralStoreStatus.SkippedStoreNewer, CentralStore.Classify("a", new System.DateTime(2020, 1, 1), "b", new System.DateTime(2025, 1, 1), null, "2.0"));
            Assert.Equal(-1, TemplateStore.CompareRevisions("1", "1.1"));
        }

        [Fact]
        public void AddTemplatesFromZipBacksUpCopiesAndRecordsSource()
        {
            using (var tmp = new TempDir())
            {
                var store = tmp.Sub("PolicyDefinitions"); tmp.Sub("PolicyDefinitions", "en-US");
                File.WriteAllText(Path.Combine(store, "blackbox.admx"), Admx("1.0"));
                File.WriteAllText(Path.Combine(store, "en-US", "blackbox.adml"), Adml("1.0"));
                File.WriteAllText(Path.Combine(store, "edge.admx"), Admx("1.5"));
                var zip = Path.Combine(tmp.Path, "custom.zip");
                using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                {
                    void Add(string n, string c) { using (var w = new StreamWriter(z.CreateEntry(n).Open())) w.Write(c); }
                    Add("templates/blackbox.admx", Admx("1.1")); Add("templates/en-US/blackbox.adml", Adml("1.1"));
                    Add("templates/classbanner.admx", Admx("1.0")); Add("templates/en-US/classbanner.adml", Adml("1.0"));
                    Add("templates/edge.admx", Admx("1.2"));
                }
                var cfg = TestData.Config(tmp.Sub("work"), store);
                var ad = new InMemoryDirectory();
                var engine = new StigEngine(cfg, ad, new AuditLog(cfg.AuditLogPath, "LAB\\admin"), new RunStore(cfg.RunsFolder), "LAB\\admin");
                var warnings = new List<string>();
                var items = engine.CompareTemplates(zip, warnings);
                Assert.Equal(CentralStoreStatus.Updated, items.Single(i => i.Source.RelativeTarget == "blackbox.admx").Status);
                Assert.Equal(CentralStoreStatus.New, items.Single(i => i.Source.RelativeTarget == "classbanner.admx").Status);
                Assert.Equal(CentralStoreStatus.SkippedStoreNewer, items.Single(i => i.Source.RelativeTarget == "edge.admx").Status);
                Assert.Contains(warnings, w => w.Contains("edge.admx"));
                engine.ExecuteAddTemplates(items, "custom.zip");
                Assert.Equal("1.1", TemplateStore.ReadRevision(Path.Combine(store, "blackbox.admx")));
                Assert.Equal("1.5", TemplateStore.ReadRevision(Path.Combine(store, "edge.admx")));
                Assert.Single(Directory.GetFiles(cfg.BackupsFolder, "PolicyDefinitions-*.zip"));
                var list = engine.ListTemplates();
                var cb = list.Single(t => t.Name == "classbanner.admx");
                Assert.Equal("custom.zip", cb.Source); Assert.Equal("Custom", cb.Category); Assert.True(cb.HasAdml);
                Assert.Equal("Windows/other", list.Single(t => t.Name == "edge.admx").Category);
                Assert.Equal("ADML missing", list.Single(t => t.Name == "edge.admx").State);
                var log = ChangeLog.From(engine.Audit.ReadAll());
                Assert.Contains(log, r => r.Kind == "Templates" && r.What == "Added custom template");
                Assert.Contains(log, r => r.Kind == "Backup");
                Assert.Equal(0, ad.ChangeCount);
            }
        }

        [Fact]
        public void ManualBackupWritesEveryGpoAndTheLinkOrder()
        {
            using (var tmp = new TempDir())
            {
                var cfg = TestData.Config(tmp.Sub("work"), tmp.Sub("cs"));
                var ad = new InMemoryDirectory(); ad.Containers.Add(TestData.ProdOu);
                var a = ad.AddGpo("Default Domain Policy"); var b = ad.AddGpo("DoD WinSvr2025 MS STIG Comp v1r3"); var c = ad.AddGpo("SITE - Banner");
                ad.Link("DC=lab,DC=test", a); ad.Link("DC=lab,DC=test", c); ad.SetLinkEnforced(c, "DC=lab,DC=test", true);
                ad.Link(TestData.ProdOu, b, enabled: false);
                var engine = new StigEngine(cfg, ad, new AuditLog(cfg.AuditLogPath, "LAB\\admin"), new RunStore(cfg.RunsFolder), "LAB\\admin");
                var dir = engine.BackupEverything();
                Assert.Contains(dir, ad.BackupFolders);
                Assert.EndsWith("-manual", dir);
                var lines = File.ReadAllLines(Path.Combine(dir, "links.csv"));
                Assert.Equal("Container,LinkOrder,GPO,GpoId,Enabled,Enforced", lines[0].TrimStart('\uFEFF'));
                Assert.StartsWith("\"DC=lab,DC=test\",\"1\",\"Default Domain Policy\"", lines[1]);
                Assert.EndsWith("\"Yes\",\"Yes\"", lines[2]);   // the banner: enabled, enforced
                Assert.EndsWith("\"No\",\"No\"", lines[3]);     // the DISA link on the OU: off
                Assert.Equal(new[] { "BackupAllGpos" }, ad.Calls.Where(x => !x.StartsWith("Get") && !x.StartsWith("SetLinkEnforced")).ToArray()); // nothing but the backup
                Assert.Contains(ChangeLog.From(engine.Audit.ReadAll()), r => r.Kind == "Backup");
            }
        }

        [Fact]
        public void LinkSiteAboveDisaAndEnforce()
        {
            using (var tmp = new TempDir())
            {
                var cfg = TestData.Config(tmp.Sub("work"), tmp.Sub("cs"));
                var ad = new InMemoryDirectory(); ad.Containers.Add(TestData.ProdOu);
                var site = ad.AddGpo("SITE - ALL - Bitlocker");
                var other = ad.AddGpo("Wallpaper");
                var disa = ad.AddGpo("DoD WinSvr2025 MS STIG Comp v1r3");
                ad.Link(TestData.ProdOu, other); ad.Link(TestData.ProdOu, disa);
                var engine = new StigEngine(cfg, ad, new AuditLog(cfg.AuditLogPath, "LAB\\admin"), new RunStore(cfg.RunsFolder), "LAB\\admin");
                var plan = engine.PlanLinkSiteAbove(site, "SITE - ALL - Bitlocker", TestData.ProdOu);
                Assert.True(plan.CanExecute);
                engine.ExecuteLinkSiteAbove(site, "SITE - ALL - Bitlocker", TestData.ProdOu);
                Assert.Equal(new[] { "Wallpaper", "SITE - ALL - Bitlocker", "DoD WinSvr2025 MS STIG Comp v1r3" }, ad.OrderNames(TestData.ProdOu));
                Assert.False(engine.PlanLinkSiteAbove(site, "SITE - ALL - Bitlocker", TestData.ProdOu).CanExecute);
                Assert.False(engine.PlanLinkSiteAbove(disa, "DoD WinSvr2025 MS STIG Comp v1r3", TestData.ProdOu).CanExecute);

                Assert.False(engine.PlanEnforceSite(site, "SITE - ALL - Bitlocker", TestData.ProdOu).CanExecute); // not an exception yet
                ad.Gpos[site].Description = "EXCEPTION: CCB-7";
                Assert.True(engine.PlanEnforceSite(site, "SITE - ALL - Bitlocker", TestData.ProdOu).CanExecute);
                engine.ExecuteEnforceSite(site, "SITE - ALL - Bitlocker", TestData.ProdOu);
                Assert.True(ad.GetLinks(TestData.ProdOu).Single(l => l.GpoName == "SITE - ALL - Bitlocker").Enforced);
                var log = ChangeLog.From(engine.Audit.ReadAll());
                Assert.Equal("Site GPO", log[0].Kind);
                Assert.Equal("Enforced site GPO link: SITE - ALL - Bitlocker", log[0].What);
                Assert.Equal("Servers ▸ Server2025", log[0].Where);
                Assert.StartsWith("When,User", ChangeLog.ToCsv(log));
            }
        }
    }
}
