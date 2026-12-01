using System.IO;
using System.Linq;
using StigGpoManager.Core;
using Xunit;

namespace StigGpoManager.Tests
{
    public class SiteWriteTests
    {
        [Fact]
        public void SecTemplateRoundTripAndLocations()
        {
            var t = SecTemplate.Parse("﻿[Unicode]\r\nUnicode=yes\r\n[Privilege Rights]\r\nSeRemoteInteractiveLogonRight = *S-1-5-32-544\r\n[Version]\r\nsignature=\"$CHICAGO$\"\r\n");
            Assert.Equal("*S-1-5-32-544", t.Get("privilege rights", "SeRemoteInteractiveLogonRight"));
            t.Set("System Access", "MinimumPasswordAge", "1");
            var again = SecTemplate.Parse(t.ToString());
            Assert.Equal("1", again.Get("System Access", "MinimumPasswordAge"));
            Assert.Equal("yes", again.Get("Unicode", "Unicode"));

            var s = GpoSettingsParser.Parse(TestData.Report("x",
                TestData.UserRight("SeDenyNetworkLogonRight", "Guests"),
                TestData.Account("MinimumPasswordAge", 1),
                TestData.SecOption("MACHINE\\System\\CurrentControlSet\\Control\\Lsa\\NoLMHash", 1, "Do not store LM hash"),
                TestData.Policy("System", "Turn off Autoplay", "Enabled")));
            Assert.Equal(("Privilege Rights", "SeDenyNetworkLogonRight"), SecTemplate.LocationOf(s.Single(x => x.Category == "UserRightsAssignment")));
            Assert.Equal(("System Access", "MinimumPasswordAge"), SecTemplate.LocationOf(s.Single(x => x.Category == "Account")));
            Assert.Equal(("Registry Values", "MACHINE\\System\\CurrentControlSet\\Control\\Lsa\\NoLMHash"), SecTemplate.LocationOf(s.Single(x => x.Category == "SecurityOptions")));
            Assert.Null(SecTemplate.LocationOf(s.Single(x => x.Category == "AdministrativeTemplate")));
        }

        [Fact]
        public void VersionBookkeeping()
        {
            Assert.Equal((3 << 16) | 6, GpoVersion.BumpMachine((3 << 16) | 5));
            Assert.Equal("[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}]" + GpoVersion.SecurityCse,
                GpoVersion.AddExtension("[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}]", GpoVersion.SecurityCse));
            Assert.Equal(GpoVersion.SecurityCse, GpoVersion.AddExtension(GpoVersion.SecurityCse, GpoVersion.SecurityCse));
            Assert.Equal("[General]\r\nVersion=7\r\ndisplayName=x\r\n", GpoVersion.SetGptIniVersion("[General]\r\nVersion=4\r\ndisplayName=x\r\n", 7));
            Assert.Equal("[General]\r\nVersion=2\r\n", GpoVersion.SetGptIniVersion("", 2));
            Assert.Equal(4, GpoVersion.ReadGptIniVersion("[General]\nVersion=4\n"));
        }

        [Fact]
        public void RegistryPolRoundTrip()
        {
            var entries = new[] { RegistryPol.Dword(@"Software\Policies\Microsoft\Edge", "SmartScreenEnabled", 1), RegistryPol.Sz(@"Software\Policies\X", "Name", "abc") };
            var back = RegistryPol.Parse(RegistryPol.Write(entries));
            Assert.Equal(2, back.Count);
            Assert.True(back[0].SameAs(entries[0]));
            Assert.Equal("abc", back[1].TypedValue);
            Assert.Equal(1u, back[0].TypedValue);
        }

        private const string AdmxText = "<?xml version=\"1.0\" encoding=\"utf-8\"?><policyDefinitions revision=\"1.0\" schemaVersion=\"1.0\"><categories><category name=\"Edge\" displayName=\"$(string.Edge)\"/></categories><policies>" +
            "<policy name=\"SmartScreen\" class=\"Machine\" displayName=\"$(string.SS)\" key=\"Software\\Policies\\Microsoft\\Edge\" valueName=\"SmartScreenEnabled\"><parentCategory ref=\"Edge\"/><enabledValue><decimal value=\"1\"/></enabledValue></policy>" +
            "<policy name=\"Allow\" class=\"Machine\" displayName=\"$(string.AL)\" key=\"Software\\Policies\\Microsoft\\Edge\"><parentCategory ref=\"Edge\"/><elements><list id=\"L\" key=\"Software\\Policies\\Microsoft\\Edge\\Allow\"/></elements></policy>" +
            "</policies></policyDefinitions>";
        private const string AdmlText = "<?xml version=\"1.0\" encoding=\"utf-8\"?><policyDefinitionResources revision=\"1.0\" schemaVersion=\"1.0\"><resources><stringTable>" +
            "<string id=\"Edge\">Microsoft Edge</string><string id=\"SS\">Configure Microsoft Defender SmartScreen</string><string id=\"AL\">Allow list</string></stringTable></resources></policyDefinitionResources>";

        [Fact]
        public void AdmxIndexFindsPolicyAndFootprint()
        {
            using (var tmp = new TempDir())
            {
                var store = tmp.Sub("pd"); tmp.Sub("pd", "en-US");
                File.WriteAllText(Path.Combine(store, "msedge.admx"), AdmxText);
                File.WriteAllText(Path.Combine(store, "en-US", "msedge.adml"), AdmlText);
                var idx = AdmxIndex.Load(store, "en-US");
                var setting = new GpoSetting { Scope = "Computer", Category = "AdministrativeTemplate", DisplayName = "Microsoft Edge/Configure Microsoft Defender SmartScreen" };
                var p = idx.Find(setting);
                Assert.Equal("SmartScreen", p.Name);
                Assert.True(p.Covers(RegistryPol.Dword(@"Software\Policies\Microsoft\Edge", "SmartScreenEnabled", 0)));
                Assert.False(p.Covers(RegistryPol.Dword(@"Software\Policies\Microsoft\Edge", "Other", 0)));
                var list = idx.Find(new GpoSetting { Scope = "Computer", DisplayName = "Microsoft Edge/Allow list" });
                Assert.True(list.Covers(RegistryPol.Sz(@"Software\Policies\Microsoft\Edge\Allow", "1", "a.example")));
                Assert.Null(idx.Find(new GpoSetting { Scope = "User", DisplayName = "Microsoft Edge/Allow list" }));
            }
        }

        private static (StigEngine e, InMemoryDirectory ad, TempDir tmp) Engine()
        {
            var tmp = new TempDir();
            var store = tmp.Sub("pd"); tmp.Sub("pd", "en-US");
            File.WriteAllText(Path.Combine(store, "msedge.admx"), AdmxText);
            File.WriteAllText(Path.Combine(store, "en-US", "msedge.adml"), AdmlText);
            var cfg = TestData.Config(tmp.Sub("work"), store);
            var ad = new InMemoryDirectory(); ad.Containers.Add(TestData.ProdOu);
            return (new StigEngine(cfg, ad, new AuditLog(cfg.AuditLogPath, "LAB\\admin"), new RunStore(cfg.RunsFolder), "LAB\\admin"), ad, tmp);
        }

        [Fact]
        public void AddMissingDisaEntriesToUserRight()
        {
            var (engine, ad, tmp) = Engine();
            using (tmp)
            {
                var disa = ad.AddGpo("DoD WinSvr2025 MS STIG Comp v1r3", TestData.Report("d", TestData.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Administrators")));
                var site = ad.AddGpo("SITE - Jump", TestData.Report("s", TestData.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Remote Desktop Users")));
                ad.SecTemplates[disa] = "[Privilege Rights]\r\nSeRemoteInteractiveLogonRight = *S-1-5-32-544\r\n";
                ad.SecTemplates[site] = "[Unicode]\r\nUnicode=yes\r\n[Privilege Rights]\r\nSeRemoteInteractiveLogonRight = *S-1-5-32-555\r\nSeDenyBatchLogonRight = *S-1-5-32-546\r\n";
                ad.Link(TestData.ProdOu, site); ad.Link(TestData.ProdOu, disa);
                var row = engine.AnalyzeSite().Rows.Single();
                Assert.Equal(Outcome.Check, row.Outcome);

                var plan = engine.PlanWriteValue(row, WriteValueMode.AddMissingDisaEntries, site, "SITE - Jump", out var w);
                Assert.True(plan.CanExecute, plan.ToText());
                Assert.Equal("*S-1-5-32-555,*S-1-5-32-544", w.NewIniValue);
                engine.ExecuteWriteValue(w);
                var t = SecTemplate.Parse(ad.SecTemplates[site]);
                Assert.Equal("*S-1-5-32-555,*S-1-5-32-544", t.Get("Privilege Rights", "SeRemoteInteractiveLogonRight"));
                Assert.Equal("*S-1-5-32-546", t.Get("Privilege Rights", "SeDenyBatchLogonRight"));
                Assert.Contains(ad.Calls, c => c.StartsWith("BackupGpo SITE - Jump"));
                Assert.Contains(ChangeLog.From(engine.Audit.ReadAll()), r => r.What == "Wrote value into site GPO: SITE - Jump");

                // DISA GPOs are never written.
                Assert.False(engine.PlanWriteValue(row, WriteValueMode.KeepSiteValue, disa, "DoD WinSvr2025 MS STIG Comp v1r3", out _).CanExecute);
            }
        }

        [Fact]
        public void KeepSiteValueCopiesAdminTemplateIntoWinningSiteGpo()
        {
            var (engine, ad, tmp) = Engine();
            using (tmp)
            {
                const string k = @"Software\Policies\Microsoft\Edge";
                var pol = TestData.Policy("Microsoft Edge", "Configure Microsoft Defender SmartScreen", "Enabled");
                var polOff = TestData.Policy("Microsoft Edge", "Configure Microsoft Defender SmartScreen", "Disabled");
                var disa = ad.AddGpo("DoD WinSvr2025 MS STIG Comp v1r3", TestData.Report("d", pol));
                var parentSite = ad.AddGpo("SITE - ALL - Browser", TestData.Report("s", polOff));
                var ouSite = ad.AddGpo("SITE - Servers", TestData.Report("o"));
                ad.Pols[LinkOrdering.NormalizeGuid(disa) + "|M"] = new System.Collections.Generic.List<PolEntry> { RegistryPol.Dword(k, "SmartScreenEnabled", 1) };
                ad.Pols[LinkOrdering.NormalizeGuid(parentSite) + "|M"] = new System.Collections.Generic.List<PolEntry> { RegistryPol.Dword(k, "SmartScreenEnabled", 0) };
                ad.Containers.Add("OU=Servers,DC=lab,DC=test");
                ad.Link("OU=Servers,DC=lab,DC=test", parentSite);
                ad.Link(TestData.ProdOu, ouSite); ad.Link(TestData.ProdOu, disa);
                var row = engine.AnalyzeSite().Rows.Single();
                Assert.Equal(Outcome.OverriddenByDisa, row.Outcome);
                Assert.Equal(new[] { "SITE - Servers" }, engine.WinningSiteGpos(TestData.ProdOu).Select(l => l.GpoName).ToArray());

                var plan = engine.PlanWriteValue(row, WriteValueMode.KeepSiteValue, ouSite, "SITE - Servers", out var w);
                Assert.True(plan.CanExecute, plan.ToText());
                engine.ExecuteWriteValue(w);
                var e = ad.ReadRegistryPol(ouSite, true).Single();
                Assert.Equal(0u, e.TypedValue);
                Assert.Equal("SmartScreenEnabled", e.ValueName);

                // A second plan has nothing left to do.
                Assert.False(engine.PlanWriteValue(row, WriteValueMode.KeepSiteValue, ouSite, "SITE - Servers", out _).CanExecute);
            }
        }
    }
}
