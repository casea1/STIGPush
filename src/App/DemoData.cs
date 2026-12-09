using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using StigGpoManager.Core;
using R = StigGpoManager.Core.GpoReportXml;

namespace StigGpoManager
{
    /// <summary>
    /// /demo mode: a simulated domain (in memory) with DISA GPOs in production, the site's own GPOs (some of which
    /// overlap DISA settings), and a new DISA package read but not imported yet. Used for training, for trying the
    /// tool without a lab, and to generate the README screenshots. Names are placeholders. Nothing here touches
    /// Active Directory or SYSVOL; all files go to %TEMP%\StigGpoManager-demo.
    /// </summary>
    public static class DemoData
    {
        public const string Domain = "lab.example.mil";
        public const string DomainDn = "DC=lab,DC=example,DC=mil";
        private const string Win11 = "OU=Win11,OU=Workstations," + DomainDn;
        private const string Win11Pilot = "OU=Pilot," + Win11;
        private const string Users = "OU=Users," + DomainDn;
        private const string UsersPilot = "OU=Pilot," + Users;
        private const string Servers = "OU=Servers," + DomainDn;
        private const string ServersPilot = "OU=Pilot," + Servers;
        private const string Infra = "OU=Infra," + Servers;
        private const string DcOu = "OU=Domain Controllers," + DomainDn;

        private static string _root;

        public static Session Create()
        {
            _root = Path.Combine(Path.GetTempPath(), "StigGpoManager-demo");
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            Directory.CreateDirectory(_root);
            var work = Path.Combine(_root, "WorkingFolder");
            var store = Path.Combine(_root, "SYSVOL", "PolicyDefinitions");
            Directory.CreateDirectory(Path.Combine(store, "en-US"));

            var configPath = Path.Combine(_root, "config.json");
            File.WriteAllText(configPath, Config(work, store));
            var session = new Session(configPath);
            if (!session.ConfigValid) throw new InvalidOperationException("Demo config invalid: " + string.Join("; ", session.Issues));

            SeedCentralStore(store, session.Config);
            var ad = Seed();
            session.ConnectDemo(ad, null);

            // A new DISA package is read (not imported): Home shows what it brings.
            var zip = BuildPackage(_root);
            session.Engine.CreateRun(zip, null, out _);
            return session;
        }

        // ---------------------------------------------------------------- config

        private static string Config(string work, string store) => $@"{{
  ""_readme"": ""DEMO configuration - simulated domain, no AD access."",
  ""Domain"": ""{Domain}"",
  ""TargetDC"": ""auto-pdc"",
  ""DisaGpoPrefix"": ""DoD "",
  ""WorkingFolder"": {Q(work)},
  ""CentralStorePath"": {Q(store)},
  ""Language"": ""en-US"",
  ""PilotGroup"": ""GPO-Pilot"",
  ""SoakDays"": 7,
  ""RequireScanGate"": false,
  ""ExceptionGpos"": [""SITE - ALL - Logon Banner"", ""SITE - ALL - Bitlocker"", ""SITE - ALL - Smartscreen""],
  ""Mappings"": [
    {M("Windows 11.*Computer", "DoD Windows 11 Computer STIG {Version}", new[] { Win11Pilot }, new[] { Win11 })},
    {M("Windows 11.*User", "DoD Windows 11 User STIG {Version}", new[] { UsersPilot }, new[] { Users })},
    {M("WinSvr 2025.*Member Server.*Computer", "DoD WinSvr 2025 MS STIG Comp {Version}", new[] { ServersPilot }, new[] { Servers })},
    {M("WinSvr 2025.*Domain Controller.*Computer", "DoD WinSvr 2025 DC STIG Comp {Version}", new string[0], new[] { DcOu })},
    {M("Defender Antivirus", "DoD Microsoft Defender Antivirus STIG Computer {Version}", new string[0], new[] { DomainDn })},
    {M("Edge", "DoD Microsoft Edge STIG Computer {Version}", new string[0], new[] { DomainDn })},
    {M("Firewall", "DoD Windows Defender Firewall STIG {Version}", new string[0], new[] { DomainDn })}
  ]
}}";

        private static string M(string match, string template, string[] pilot, string[] prod) =>
            $@"{{ ""Match"": ""{match}"", ""NameTemplate"": ""{template}"", ""PilotTargets"": [{string.Join(", ", pilot.Select(p => "\"" + p + "\""))}], ""ProdTargets"": [{string.Join(", ", prod.Select(p => "\"" + p + "\""))}] }}";

        private static string Q(string s) => "\"" + s.Replace("\\", "\\\\") + "\"";

        // ---------------------------------------------------------------- settings (shared by AD and the package)

        private const string Rdp = "Windows Components/Remote Desktop Services/Remote Desktop Session Host/Device and Resource Redirection";
        private const string EventLog = "Windows Components/Event Log Service/Security";
        private const string Lanman = "Network/Lanman Workstation";
        private const string Defender = "Windows Components/Microsoft Defender Antivirus/Security Intelligence Updates";
        private const string EdgeCat = "Microsoft Edge/SmartScreen settings";

        private static string Win11Comp(bool v12) => R.Report("Win11", new[]
        {
            R.Policy(Rdp, "Do not allow drive redirection", "Enabled"),
            R.Policy(EventLog, "Specify the maximum log file size (KB)", "Enabled"),
            R.UserRight("SeDenyRemoteInteractiveLogonRight", "BUILTIN\\Guests", "NT AUTHORITY\\Local account"),
            R.Account("MinimumPasswordLength", 14),
            R.Policy("Windows Components/AutoPlay Policies", "Turn off Autoplay", "Enabled"),
            R.SecOption(@"MACHINE\System\CurrentControlSet\Control\Lsa\LmCompatibilityLevel", 5, "Network security: LAN Manager authentication level"),
        }.Concat(v12 ? new[] { R.Policy(Lanman, "Require Encryption", "Enabled"), R.Policy("System/Credentials Delegation", "Remote host allows delegation of non-exportable credentials", "Enabled") } : new string[0]).ToArray());

        private static string Win11User(bool v12) => R.Report("Win11 User", new[]
        {
            R.Policy("Windows Components/Attachment Manager", "Do not preserve zone information in file attachments", "Disabled"),
        }.Concat(v12 ? new[] { R.Policy("Windows Components/Windows Copilot", "Turn off Windows Copilot", "Enabled") } : new string[0]).ToArray());

        private static string MsComp(bool v5) => R.Report("WinSvr MS", new[]
        {
            R.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Administrators"),
            R.UserRight("SeDenyNetworkLogonRight", "BUILTIN\\Guests", "NT AUTHORITY\\Local account"),
            R.Account("MinimumPasswordLength", 14),
            R.Policy(Lanman, "Enable insecure guest logons", "Disabled"),
        }.Concat(v5 ? new[] { R.SecOption(@"MACHINE\System\CurrentControlSet\Services\LanmanWorkstation\Parameters\RequireSecuritySignature", 1, "Microsoft network client: Digitally sign communications (always)") } : new string[0]).ToArray());

        private static string DcComp(bool v5) => R.Report("WinSvr DC", new[]
        {
            R.SecOption(@"MACHINE\System\CurrentControlSet\Services\NTDS\Parameters\LDAPServerIntegrity", 2, "Domain controller: LDAP server signing requirements"),
            R.Account("MinimumPasswordLength", 14),
        }.Concat(v5 ? new[] { R.SecOption(@"MACHINE\System\CurrentControlSet\Services\NTDS\Parameters\LdapEnforceChannelBinding", 2, "Domain controller: LDAP server channel binding token requirements") } : new string[0]).ToArray());

        private static string DefenderComp(bool v11) => R.Report("Defender", new[]
        {
            R.Policy(Defender, "Define the number of days before spyware security intelligence is considered out of date", "Enabled"),
            R.Policy("Windows Components/Microsoft Defender Antivirus/MAPS", "Join Microsoft MAPS", "Enabled"),
        }.Concat(v11 ? new[] { R.Policy("Windows Components/Microsoft Defender Antivirus/Network Inspection System", "Turn on protocol recognition", "Enabled") } : new string[0]).ToArray());

        private static string EdgeComp(bool v6) => R.Report("Edge", new[]
        {
            R.Policy(EdgeCat, "Prevent bypassing Microsoft Defender SmartScreen prompts for sites", "Enabled"),
            R.Policy("Microsoft Edge", "Allow Google Cast to connect to Cast devices on all IP addresses", "Disabled"),
        }.Concat(v6 ? new[] { R.Policy("Microsoft Edge", "Control where security restrictions on insecure origins apply", "Enabled") } : new string[0]).ToArray());

        private static string Firewall() => R.Report("Firewall", R.Policy("Network/Network Connections/Windows Defender Firewall/Domain Profile", "Windows Defender Firewall: Protect all network connections", "Enabled"));

        // ---------------------------------------------------------------- the domain

        private static InMemoryDirectory Seed()
        {
            var ad = new InMemoryDirectory(Domain);
            foreach (var dn in new[] { Win11, Win11Pilot, Users, UsersPilot, Servers, ServersPilot, Infra, DcOu, "OU=Workstations," + DomainDn }) ad.Containers.Add(dn);

            string Gpo(string name, string report = null, int ageDays = 200)
            {
                var id = ad.AddGpo(name, report);
                ad.Gpos[id].CreationTime = ad.Gpos[id].ModificationTime = DateTime.Now.AddDays(-ageDays);
                return id;
            }

            // Site GPOs on the domain root (linked first = higher precedence than the DISA GPOs below them).
            var banner = Gpo("SITE - ALL - Logon Banner", R.Report("b", R.SecOption(@"MACHINE\Software\Microsoft\Windows\CurrentVersion\Policies\System\LegalNoticeCaption", 2, "Interactive logon: Message title")));
            var rdp = Gpo("SITE - ALL - Remote Desktop", R.Report("r", R.Policy(Rdp, "Do not allow drive redirection", "Disabled")));
            var evt = Gpo("SITE - ALL - Event Forwarding", R.Report("e", R.Policy(EventLog, "Specify the maximum log file size (KB)", "Disabled")));
            var smart = Gpo("SITE - ALL - Smartscreen", R.Report("s", R.Policy(EdgeCat, "Prevent bypassing Microsoft Defender SmartScreen prompts for sites", "Enabled")));
            var acct = Gpo("SITE - Domain - Account Policy", R.Report("a", R.Account("MinimumPasswordLength", 14), R.Account("LockoutBadCount", 3)));
            var quiet = new[] { "SITE - ALL - Bitlocker", "SITE - ALL - Wallpaper", "SITE - ALL - Time Sync", "SITE - ALL - Printers", "SITE - ALL - Power", "SITE - ALL - Proxy",
                                "SITE - ALL - Audit Collector", "SITE - ALL - Class Banner", "SITE - ALL - Mapped Drives" }.Select(n => Gpo(n)).ToList();
            // Exception GPOs carry the tag in their comment; Smartscreen is Enforced without it (reported as not approved).
            ad.Gpos[banner].Description = "EXCEPTION: CCB-0001 site logon banner text";
            ad.Gpos[quiet[0]].Description = "EXCEPTION: CCB-0002 BitLocker recovery to AD";
            ad.Link(DomainDn, banner); ad.SetLinkEnforced(banner, DomainDn, true);
            foreach (var id in new[] { rdp, evt, smart, acct }.Concat(quiet)) ad.Link(DomainDn, id);
            ad.SetLinkEnforced(quiet[0], DomainDn, true);
            ad.SetLinkEnforced(smart, DomainDn, true);

            var defender = Gpo("DoD Microsoft Defender Antivirus STIG Computer v2r10", DefenderComp(false));
            var edge = Gpo("DoD Microsoft Edge STIG Computer v2r5", EdgeComp(false));
            var fw = Gpo("DoD Windows Defender Firewall STIG v2r2", Firewall());
            ad.Link(DomainDn, defender); ad.Link(DomainDn, edge); ad.Link(DomainDn, fw);
            ad.Link(DomainDn, Gpo("SITE - ALL - Windows Update")); // below the DISA GPOs: reported as out of order
            // Linked after (below) the DISA GPO on the same container: DISA wins.
            var defUpd = Gpo("SITE - ALL - Defender Updates", R.Report("d", R.Policy(Defender, "Define the number of days before spyware security intelligence is considered out of date", "Disabled")));
            ad.Link(DomainDn, defUpd);
            ad.Link(DomainDn, Gpo("Default Domain Policy", R.Report("ddp", R.Account("MinimumPasswordLength", 14), R.Account("LockoutBadCount", 3)), 900));

            // Workstations
            var w11deny = Gpo("SITE - Win11 - Deny Tier0 Logon", R.Report("t", R.UserRight("SeDenyRemoteInteractiveLogonRight", "LAB\\Tier0 Admins")));
            var w11 = Gpo("DoD Windows 11 Computer STIG v2r11", Win11Comp(false));
            Gpo("DoD Windows 11 Computer STIG v2r10", Win11Comp(false), 290);
            ad.Link(Win11, w11deny); ad.Link(Win11, w11);
            var w11u = Gpo("DoD Windows 11 User STIG v2r11", Win11User(false));
            ad.Link(Users, w11u);

            // Servers
            var srvDeny = Gpo("SITE - Servers - Deny Tier0 Logon", R.Report("x", R.UserRight("SeDenyNetworkLogonRight", "BUILTIN\\Guests", "NT AUTHORITY\\Local account", "LAB\\Tier0 Admins")));
            var ms = Gpo("DoD WinSvr 2025 MS STIG Comp v1r4", MsComp(false));
            var msOld = Gpo("DoD WinSvr 2025 MS STIG Comp v1r3", MsComp(false), 290);
            ad.Link(Servers, srvDeny); ad.Link(Servers, ms); ad.Link(Servers, msOld, enabled: false);
            var infra = Gpo("SITE - Infra - Logon Rights", R.Report("i", R.UserRight("SeRemoteInteractiveLogonRight", "BUILTIN\\Administrators", "LAB\\Infra Admins")));
            ad.Link(Infra, infra);

            // Domain controllers
            var dcOver = Gpo("SITE - DC - STIG Overrides", R.Report("o", R.SecOption(@"MACHINE\System\CurrentControlSet\Services\NTDS\Parameters\LDAPServerIntegrity", 1, "Domain controller: LDAP server signing requirements")));
            var dc = Gpo("DoD WinSvr 2025 DC STIG Comp v1r4", DcComp(false));
            ad.Link(DcOu, dcOver); ad.Link(DcOu, dc);
            var ddcp = Gpo("Default Domain Controllers Policy", R.Report("ddcp", R.SecOption(@"MACHINE\System\CurrentControlSet\Services\NTDS\Parameters\LdapEnforceChannelBinding", 0, "Domain controller: LDAP server channel binding token requirements")), 900);
            ad.Link(DcOu, ddcp); ad.SetLinkEnforced(ddcp, DcOu, true); // a Default GPO Enforced over DISA: reported

            // Values the Fix dialog can copy (GptTmpl.inf of the security-setting GPOs).
            ad.SecTemplates[w11deny] = "[Unicode]\r\nUnicode=yes\r\n[Privilege Rights]\r\nSeDenyRemoteInteractiveLogonRight = *S-1-5-21-1000-2000-3000-1105\r\n";
            ad.SecTemplates[w11] = "[Unicode]\r\nUnicode=yes\r\n[Privilege Rights]\r\nSeDenyRemoteInteractiveLogonRight = *S-1-5-32-546,*S-1-5-113\r\n";

            ad.Computers[Win11Pilot] = new List<string> { "ws-pilot01", "ws-pilot02", "ws-pilot03" }.Select(c => c + "." + Domain).ToList();
            ad.Computers[ServersPilot] = new List<string> { "srv-pilot01." + Domain, "srv-pilot02." + Domain };
            ad.Computers[UsersPilot] = new List<string>();
            ad.Computers[Servers] = new List<string> { "srv-app01", "srv-app02", "srv-sql01", "srv-file01" }.Select(c => c + "." + Domain).ToList();
            ad.Computers[Win11] = Enumerable.Range(1, 24).Select(i => $"ws{i:00}.{Domain}").ToList();
            return ad;
        }

        // ---------------------------------------------------------------- the package

        private static string BuildPackage(string root)
        {
            var month = System.Globalization.CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(Core.Timeline.ReleaseAtOrBefore(DateTime.Now).Month);
            var year = Core.Timeline.ReleaseAtOrBefore(DateTime.Now).Year;
            var src = Path.Combine(root, "pkgsrc", $"{month} {year} DISA STIG GPO Package");
            void B(string folder, string name, string report) => Backup(Path.Combine(src, folder, "GPOs"), name, report);
            B("DoD Windows 11 v2r12", "DoD Windows 11 STIG Computer v2r12", Win11Comp(true));
            B("DoD Windows 11 v2r12", "DoD Windows 11 STIG User v2r12", Win11User(true));
            B("DoD Windows 11 v2r12", "Local Policy - DoD Windows 11 STIG Computer v2r12", Win11Comp(true));
            B("DoD WinSvr 2025 MS and DC v1r5", "DoD WinSvr 2025 Member Server STIG Computer v1r5", MsComp(true));
            B("DoD WinSvr 2025 MS and DC v1r5", "DoD WinSvr 2025 Domain Controller STIG Computer v1r5", DcComp(true));
            B("DoD Microsoft Defender Antivirus v2r11", "DoD Microsoft Defender Antivirus STIG Computer v2r11", DefenderComp(true));
            B("DoD Microsoft Edge v2r6", "DoD Microsoft Edge STIG Computer v2r6", EdgeComp(true));
            B("DoD Windows Defender Firewall v2r2", "DoD Windows Defender Firewall STIG v2r2", Firewall());
            B("DoD Google Chrome v2r11", "DoD Google Chrome STIG Computer v2r11", R.Report("chrome",
                R.Policy("Google/Google Chrome", "Allow download restrictions", "Enabled"), R.Policy("Google/Google Chrome", "Enable remote access hosts", "Disabled")));
            B("DoD Microsoft Office 365 ProPlus v3r2", "DoD Microsoft Office 365 ProPlus STIG Computer v3r2", R.Report("office", R.Policy("Microsoft Office 2016/Security Settings", "Macro Runtime Scan Scope", "Enabled")));
            B("DoD Adobe Acrobat Pro DC Continuous v2r1", "DoD Adobe Acrobat Pro DC Continuous STIG Computer v2r1", R.Report("adobe"));

            var admx = Path.Combine(src, "ADMX Templates", "Microsoft");
            Admx(Path.Combine(admx), "SecGuide", "1.4", new DateTime(2026, 9, 15));
            Admx(Path.Combine(admx), "MSS-legacy", "1.0", new DateTime(2024, 3, 1));
            Admx(Path.Combine(src, "DoD Google Chrome v2r11", "ADMX"), "chrome", "1.18", new DateTime(2026, 9, 1));
            Admx(Path.Combine(src, "DoD Microsoft Edge v2r6", "ADMX"), "msedge", "1.21", new DateTime(2026, 9, 1));
            Admx(Path.Combine(src, "DoD Microsoft Office 365 ProPlus v3r2", "ADMX"), "office16", "1.32", new DateTime(2026, 9, 1));

            var zip = Path.Combine(root, $"U_STIG_GPO_Package_{month}_{year}.zip");
            ZipFile.CreateFromDirectory(Path.Combine(root, "pkgsrc"), zip);
            return zip;
        }

        private static void SeedCentralStore(string store, AppConfig cfg)
        {
            foreach (var (n, rev, date) in new[] { ("LAPS", "1.0", new DateTime(2025, 10, 2)), ("WindowsUpdate", "1.0", new DateTime(2025, 10, 2)), ("TerminalServer", "1.2", new DateTime(2025, 10, 2)),
                                                   ("SecGuide", "1.3", new DateTime(2026, 6, 1)), ("MSS-legacy", "1.0", new DateTime(2024, 3, 1)), ("msedge", "1.20", new DateTime(2026, 7, 9)),
                                                   ("Blackbox", "1.0", new DateTime(2026, 11, 10)) })
                Admx(store, n, rev, date);
            var m = TemplateManifest.Load(cfg.TemplateManifestPath);
            m.Record("Blackbox.admx", "Blackbox 0.37.0", "Custom", null);
            m.Record("en-US\\Blackbox.adml", "Blackbox 0.37.0", "Custom", null);
            foreach (var f in new[] { "SecGuide", "MSS-legacy", "msedge" }) m.Record(f + ".admx", "DISA package", "DISA", null);
            m.Save();
        }

        /// <summary>A zip of in-house ADMX templates (for the Add templates screenshot).</summary>
        public static string CustomTemplatesZip()
        {
            var src = Path.Combine(_root ?? Path.GetTempPath(), "custom-templates");
            Admx(src, "Blackbox", "1.1", DateTime.Now.AddDays(-2));
            Admx(src, "ClassBanner", "1.0", DateTime.Now.AddDays(-2));
            var zip = Path.Combine(_root ?? Path.GetTempPath(), "in-house-templates.zip");
            if (File.Exists(zip)) File.Delete(zip);
            ZipFile.CreateFromDirectory(src, zip);
            return zip;
        }

        private static void Admx(string folder, string name, string revision, DateTime date)
        {
            WriteFile(Path.Combine(folder, name + ".admx"), $"<?xml version=\"1.0\" encoding=\"utf-8\"?><policyDefinitions revision=\"{revision}\" schemaVersion=\"1.0\"><policies/></policyDefinitions>", date);
            WriteFile(Path.Combine(folder, "en-US", name + ".adml"), $"<?xml version=\"1.0\" encoding=\"utf-8\"?><policyDefinitionResources revision=\"{revision}\" schemaVersion=\"1.0\"/>", date);
        }

        private static void Backup(string gposFolder, string displayName, string report)
        {
            var id = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
            var dir = Path.Combine(gposFolder, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "bkupInfo.xml"),
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><BackupInst xmlns=\"http://www.microsoft.com/GroupPolicy/GPOOperations/Manifest\">" +
                $"<GPOGuid><![CDATA[{{{Guid.NewGuid().ToString().ToUpperInvariant()}}}]]></GPOGuid><GPODomain><![CDATA[disa.mil]]></GPODomain>" +
                $"<BackupTime><![CDATA[2026-09-20T10:00:00]]></BackupTime><ID><![CDATA[{id}]]></ID><GPODisplayName><![CDATA[{displayName}]]></GPODisplayName></BackupInst>");
            File.WriteAllText(Path.Combine(dir, "gpreport.xml"), report);
            File.WriteAllText(Path.Combine(dir, "Backup.xml"), "<GroupPolicyBackupScheme/>");
        }

        private static void WriteFile(string path, string content, DateTime localTime)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
            File.SetLastWriteTime(path, localTime);
        }
    }
}
