using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Xml;
using StigGpoManager.Core;

namespace StigGpoManager
{
    /// <summary>
    /// IGpoDirectory implemented with the in-box GroupPolicy and ActiveDirectory PowerShell modules,
    /// hosted in-process (Windows PowerShell 5.1). Every cmdlet gets -Server pinned to one DC (the PDC
    /// emulator by default) so all changes land on the same DC. Calls are serialized on one runspace.
    /// </summary>
    public sealed class PowerShellDirectory : IGpoDirectory, IDisposable
    {
        private readonly Runspace _runspace;
        private readonly object _lock = new object();
        private readonly string _domain;

        public string Server { get; }

        /// <summary>Each cmdlet invocation, for the log pane ("PS&gt; New-GPLink ...").</summary>
        public event Action<string> CommandLog;

        public PowerShellDirectory(AppConfig config)
        {
            _domain = config.Domain;
            var iss = InitialSessionState.CreateDefault2();
            iss.ImportPSModule(new[] { "GroupPolicy", "ActiveDirectory" });
            _runspace = RunspaceFactory.CreateRunspace(iss);
            _runspace.Open();

            if (string.Equals(config.TargetDC, "auto-pdc", StringComparison.OrdinalIgnoreCase))
            {
                var d = Invoke("Get-ADDomain", new Dictionary<string, object> { { "Identity", _domain }, { "Server", _domain } }).FirstOrDefault()
                        ?? throw new InvalidOperationException($"Get-ADDomain returned nothing for {_domain}.");
                Server = Str(d, "PDCEmulator");
            }
            else
            {
                Server = config.TargetDC;
            }
        }

        public void Dispose() => _runspace?.Dispose();

        // ------------------------------------------------------------------ invocation helpers

        private List<PSObject> Invoke(string command, IDictionary<string, object> parameters)
        {
            lock (_lock)
            {
                using (var ps = PowerShell.Create())
                {
                    ps.Runspace = _runspace;
                    ps.AddCommand(command);
                    foreach (var kv in parameters) ps.AddParameter(kv.Key, kv.Value);
                    ps.AddParameter("ErrorAction", "Stop");
                    CommandLog?.Invoke("PS> " + command + " " + string.Join(" ", parameters.Select(kv => "-" + kv.Key + " " + Quote(kv.Value))));
                    try
                    {
                        var result = ps.Invoke().Where(o => o != null).ToList();
                        if (ps.HadErrors && ps.Streams.Error.Count > 0)
                            throw new InvalidOperationException(string.Join("; ", ps.Streams.Error.Select(e => e.ToString())));
                        return result;
                    }
                    catch (RuntimeException ex)
                    {
                        throw new InvalidOperationException(ex.Message, ex);
                    }
                }
            }
        }

        /// <summary>Runs a script block with named parameters (for things a single cmdlet cannot do).</summary>
        private List<PSObject> Script(string script, IDictionary<string, object> parameters)
        {
            lock (_lock)
            {
                using (var ps = PowerShell.Create())
                {
                    ps.Runspace = _runspace;
                    ps.AddScript(script);
                    foreach (var kv in parameters) ps.AddParameter(kv.Key, kv.Value);
                    try
                    {
                        var result = ps.Invoke().Where(o => o != null).ToList();
                        if (ps.HadErrors && ps.Streams.Error.Count > 0)
                            throw new InvalidOperationException(string.Join("; ", ps.Streams.Error.Select(e => e.ToString())));
                        return result;
                    }
                    catch (RuntimeException ex)
                    {
                        throw new InvalidOperationException(ex.Message, ex);
                    }
                }
            }
        }

        private static string Quote(object v) =>
            v is string s ? "'" + s.Replace("'", "''") + "'" : v is SwitchParameter ? "" : Convert.ToString(v);

        private Dictionary<string, object> P(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        private Dictionary<string, object> Gp(params object[] kv)
        {
            var d = P(kv);
            d["Domain"] = _domain;
            d["Server"] = Server;
            return d;
        }

        private static object Prop(PSObject o, string name) => o?.Properties[name]?.Value;

        private static string Str(PSObject o, string name)
        {
            var v = Prop(o, name);
            if (v is PSObject p) v = p.BaseObject;
            return v == null ? null : Convert.ToString(v);
        }

        private static string GuidStr(object v)
        {
            if (v is PSObject p) v = p.BaseObject;
            if (v is Guid g) return g.ToString("B").ToUpperInvariant();
            return LinkOrdering.NormalizeGuid(Convert.ToString(v));
        }

        private static Guid ToGuid(string id) => Guid.Parse(id);

        private static bool Bool(PSObject o, string name)
        {
            var v = Prop(o, name);
            if (v is PSObject p) v = p.BaseObject;
            return v is bool b ? b : string.Equals(Convert.ToString(v), "True", StringComparison.OrdinalIgnoreCase);
        }

        private static GpoInfo ToGpo(PSObject o) => new GpoInfo
        {
            Id = GuidStr(Prop(o, "Id")),
            DisplayName = Str(o, "DisplayName"),
            Description = Str(o, "Description"),
            CreationTime = Prop(o, "CreationTime") is DateTime c ? c : DateTime.MinValue,
            ModificationTime = Prop(o, "ModificationTime") is DateTime m ? m : DateTime.MinValue,
            GpoStatus = Str(o, "GpoStatus"),
        };

        // ------------------------------------------------------------------ IGpoDirectory

        public DomainInfo GetDomain()
        {
            var d = Invoke("Get-ADDomain", P("Identity", _domain, "Server", Server)).First();
            var info = new DomainInfo
            {
                DnsRoot = Str(d, "DNSRoot"),
                NetBiosName = Str(d, "NetBIOSName"),
                DistinguishedName = Str(d, "DistinguishedName"),
                PdcEmulator = Str(d, "PDCEmulator"),
                DomainSid = Convert.ToString(Prop(PSObject.AsPSObject(Prop(d, "DomainSID")), "Value")),
            };
            foreach (var dc in Invoke("Get-ADDomainController", P("Filter", "*", "Server", Server)))
                info.DomainControllers.Add(Str(dc, "HostName"));
            return info;
        }

        /// <summary>
        /// True if the OU / container exists. A missing DN is "false", never an exception: AD cmdlets throw a
        /// terminating ADIdentityNotFoundException for a missing object, which -ErrorAction SilentlyContinue does
        /// not suppress, so it is caught here. Other errors (DC unreachable, access denied) still throw.
        /// </summary>
        public bool ContainerExists(string dn)
        {
            var r = Script(@"param($dn, $s)
try { [bool](Get-ADObject -Identity $dn -Server $s -ErrorAction Stop) }
catch [Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException] { $false }
catch { if ($_.Exception.Message -match 'not found|no such object|cannot find an object') { $false } else { throw } }",
                           P("dn", dn, "s", Server));
            return r.Count > 0 && r[0].BaseObject is bool b && b;
        }

        public bool GroupExists(string name)
        {
            var r = Script("param($n, $s) [bool](Get-ADGroup -LDAPFilter \"(|(sAMAccountName=$n)(name=$n))\" -Server $s)",
                           P("n", EscapeLdap(name), "s", Server));
            return r.Count > 0 && r[0].BaseObject is bool b && b;
        }

        private static string EscapeLdap(string v) =>
            (v ?? "").Replace("\\", "\\5c").Replace("*", "\\2a").Replace("(", "\\28").Replace(")", "\\29").Replace("\0", "\\00");

        public List<GpoInfo> GetAllGpos() => Invoke("Get-GPO", Gp("All", new SwitchParameter(true))).Select(ToGpo).ToList();

        public GpoInfo GetGpoByName(string name) =>
            GetAllGpos().FirstOrDefault(g => string.Equals(g.DisplayName, name, StringComparison.OrdinalIgnoreCase));

        public string GetGpoReportXml(string gpoId) =>
            Convert.ToString(Invoke("Get-GPOReport", Gp("Guid", ToGuid(gpoId), "ReportType", "Xml")).First().BaseObject);

        public List<GpoLinkLocation> GetGpoLinkLocations(string gpoId)
        {
            var doc = PackageScanner.LoadXmlString(GetGpoReportXml(gpoId));
            var list = new List<GpoLinkLocation>();
            foreach (XmlNode n in doc.SelectNodes("/*[local-name()='GPO']/*[local-name()='LinksTo']"))
            {
                string T(string l) => n.SelectSingleNode($"*[local-name()='{l}']")?.InnerText;
                list.Add(new GpoLinkLocation
                {
                    SomPath = T("SOMPath"),
                    Enabled = string.Equals(T("Enabled"), "true", StringComparison.OrdinalIgnoreCase),
                    NoOverride = string.Equals(T("NoOverride"), "true", StringComparison.OrdinalIgnoreCase),
                });
            }
            return list;
        }

        public List<LinkInfo> GetLinks(string targetDn)
        {
            var inh = Invoke("Get-GPInheritance", Gp("Target", targetDn)).First();
            var links = new List<LinkInfo>();
            if (Prop(inh, "GpoLinks") is IEnumerable e)
            {
                foreach (var raw in e)
                {
                    var l = PSObject.AsPSObject(raw);
                    links.Add(new LinkInfo
                    {
                        GpoId = GuidStr(Prop(l, "GpoId")),
                        GpoName = Str(l, "DisplayName"),
                        Enabled = Bool(l, "Enabled"),
                        Enforced = Bool(l, "Enforced"),
                        Order = Convert.ToInt32(Prop(l, "Order")),
                    });
                }
            }
            return links.OrderBy(l => l.Order).ToList();
        }

        public void NewLink(string gpoId, string targetDn, int order, bool enabled) =>
            Invoke("New-GPLink", Gp("Guid", ToGuid(gpoId), "Target", targetDn, "LinkEnabled", enabled ? "Yes" : "No", "Order", order));

        public void SetLinkEnabled(string gpoId, string targetDn, bool enabled) =>
            Invoke("Set-GPLink", Gp("Guid", ToGuid(gpoId), "Target", targetDn, "LinkEnabled", enabled ? "Yes" : "No"));

        public void SetLinkOrder(string gpoId, string targetDn, int order) =>
            Invoke("Set-GPLink", Gp("Guid", ToGuid(gpoId), "Target", targetDn, "Order", order));

        public void RemoveLink(string gpoId, string targetDn) =>
            Invoke("Remove-GPLink", Gp("Guid", ToGuid(gpoId), "Target", targetDn));

        public void SetLinkEnforced(string gpoId, string targetDn, bool enforced) =>
            Invoke("Set-GPLink", Gp("Guid", ToGuid(gpoId), "Target", targetDn, "Enforced", enforced ? "Yes" : "No"));

        // ------------------------------------------------------------------ SYSVOL settings (site GPO writes)

        private string GpoFolder(string gpoId) =>
            $@"\\{Server}\SYSVOL\{_domain}\Policies\{ToGuid(gpoId).ToString("B").ToUpperInvariant()}";

        private string SecTemplatePath(string gpoId) => System.IO.Path.Combine(GpoFolder(gpoId), @"Machine\Microsoft\Windows NT\SecEdit\GptTmpl.inf");

        public string ReadSecurityTemplate(string gpoId)
        {
            var p = SecTemplatePath(gpoId);
            CommandLog?.Invoke("read " + p);
            return System.IO.File.Exists(p) ? System.IO.File.ReadAllText(p) : null;
        }

        public void WriteSecurityTemplate(string gpoId, string text)
        {
            var p = SecTemplatePath(gpoId);
            CommandLog?.Invoke("write " + p);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p));
            var tmp = p + ".stiggpo.tmp";
            System.IO.File.WriteAllText(tmp, text, new System.Text.UnicodeEncoding(false, true));
            if (System.IO.File.Exists(p)) System.IO.File.Replace(tmp, p, null); else System.IO.File.Move(tmp, p);

            // The client applies a GPO only when its version changed and the security extension is listed.
            var dn = $"CN={ToGuid(gpoId).ToString("B").ToUpperInvariant()},CN=Policies,CN=System,{AppConfig.DomainToDn(_domain)}";
            var cur = Script("param($Server,$Dn) $o = [ADSI](\"LDAP://$Server/$Dn\"); [pscustomobject]@{ V = [int]$o.versionNumber.Value; E = [string]$o.gPCMachineExtensionNames.Value }",
                             P("Server", Server, "Dn", dn)).First();
            var gptIni = System.IO.Path.Combine(GpoFolder(gpoId), "GPT.INI");
            var iniText = System.IO.File.Exists(gptIni) ? System.IO.File.ReadAllText(gptIni) : "[General]\r\n";
            var version = Math.Max(GpoVersion.BumpMachine(GpoVersion.ReadGptIniVersion(iniText)), GpoVersion.BumpMachine(Convert.ToInt32(Prop(cur, "V"))));
            var ext = GpoVersion.AddExtension(Str(cur, "E"), GpoVersion.SecurityCse);
            Script("param($Server,$Dn,$V,$E) $o = [ADSI](\"LDAP://$Server/$Dn\"); $o.Put('versionNumber', [int]$V); $o.Put('gPCMachineExtensionNames', $E); $o.SetInfo()",
                   P("Server", Server, "Dn", dn, "V", version, "E", ext));
            System.IO.File.WriteAllText(gptIni, GpoVersion.SetGptIniVersion(iniText, version), System.Text.Encoding.ASCII);
            CommandLog?.Invoke($"versionNumber={version}, gPCMachineExtensionNames={ext} on {dn}");
        }

        public List<PolEntry> ReadRegistryPol(string gpoId, bool machine)
        {
            var p = System.IO.Path.Combine(GpoFolder(gpoId), machine ? "Machine" : "User", "Registry.pol");
            CommandLog?.Invoke("read " + p);
            return System.IO.File.Exists(p) ? RegistryPol.Parse(System.IO.File.ReadAllBytes(p)) : new List<PolEntry>();
        }

        private static string Hive(bool machine, string key) => (machine ? "HKLM\\" : "HKCU\\") + key;

        public void SetRegistryValue(string gpoId, bool machine, PolEntry e)
        {
            if (e.IsDeleteMarker)
            {
                if (!e.ValueName.StartsWith("**del.", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cannot write " + e.ValueName + " entries; use GPMC.");
                Invoke("Set-GPRegistryValue", Gp("Guid", ToGuid(gpoId), "Key", Hive(machine, e.Key), "ValueName", e.ValueName.Substring(6), "Disable", new SwitchParameter(true)));
                return;
            }
            var value = e.TypedValue;
            if (value is uint u) value = unchecked((int)u);
            else if (value is ulong ul) value = unchecked((long)ul);
            Invoke("Set-GPRegistryValue", Gp("Guid", ToGuid(gpoId), "Key", Hive(machine, e.Key), "ValueName", e.ValueName ?? "", "Type", e.TypeName, "Value", value));
        }

        public void RemoveRegistryValue(string gpoId, bool machine, string key, string valueName) =>
            Invoke("Remove-GPRegistryValue", Gp("Guid", ToGuid(gpoId), "Key", Hive(machine, key), "ValueName", valueName ?? ""));

        /// <summary>
        /// The links that apply to a container, in Group Policy precedence. Get-GPInheritance lists them (and leaves out
        /// what block inheritance stops), but the Order of an inherited link is its link order on its own container, not
        /// its precedence here, so the precedence is worked out from Target, Enforced and that link order.
        /// </summary>
        public List<LinkInfo> GetInheritance(string targetDn)
        {
            var inh = Invoke("Get-GPInheritance", Gp("Target", targetDn)).First();
            var links = new List<LinkInfo>();
            if (Prop(inh, "InheritedGpoLinks") is IEnumerable e)
            {
                foreach (var raw in e)
                {
                    var l = PSObject.AsPSObject(raw);
                    links.Add(new LinkInfo
                    {
                        GpoId = GuidStr(Prop(l, "GpoId")), GpoName = Str(l, "DisplayName"),
                        Enabled = Bool(l, "Enabled"), Enforced = Bool(l, "Enforced"),
                        Order = Convert.ToInt32(Prop(l, "Order")), Target = Str(l, "Target"),
                    });
                }
            }
            links = links.Where(l => l.Enabled).ToList();
            // Link order on each link's own container (the GpoLinks of that container), read once per container.
            foreach (var g in links.GroupBy(l => AppConfig.NormalizeDn(l.Target) ?? "", StringComparer.OrdinalIgnoreCase).ToList())
            {
                if (g.Key.Length == 0) continue;
                List<LinkInfo> own;
                try { own = GetLinks(g.Key); } catch { continue; }
                foreach (var l in g)
                {
                    var o = own.FirstOrDefault(x => LinkOrdering.SameGpo(x.GpoId, l.GpoId));
                    if (o != null) { l.Order = o.Order; l.Enforced = l.Enforced || o.Enforced; }
                }
            }
            return SiteAnalyzer.SortByPrecedence(links);
        }

        public GpoInfo ImportNewGpo(string backupRoot, string backupId, string targetName, string migrationTable = null)
        {
            // Rule 1: never import over an existing GPO. -CreateIfNeeded would silently overwrite one.
            if (GetGpoByName(targetName) != null)
                throw new InvalidOperationException($"A GPO named '{targetName}' already exists; refusing to import over it.");
            var p = Gp("BackupId", ToGuid(backupId), "Path", backupRoot, "TargetName", targetName, "CreateIfNeeded", new SwitchParameter(true));
            if (!string.IsNullOrEmpty(migrationTable)) p["MigrationTable"] = migrationTable;
            var r = Invoke("Import-GPO", p);
            return ToGpo(r.First());
        }

        /// <summary>Sets the GPO comment and reads it back from the DC: a write that did not stick is an error, not a silent success.</summary>
        public void SetGpoDescription(string gpoId, string description)
        {
            var r = Script(@"param($id, $d, $s, $text)
$g = Get-GPO -Guid $id -Domain $d -Server $s -ErrorAction Stop
$g.Description = $text
(Get-GPO -Guid $id -Domain $d -Server $s -ErrorAction Stop).Description",
                   P("id", ToGuid(gpoId), "d", _domain, "s", Server, "text", description));
            var saved = r.Count > 0 ? Convert.ToString(r[r.Count - 1].BaseObject) : null;
            if (!string.Equals((saved ?? "").Trim(), (description ?? "").Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException($"the comment did not save on {Server} (read back: '{saved}').");
        }

        public void BackupAllGpos(string folder) =>
            Invoke("Backup-GPO", Gp("All", new SwitchParameter(true), "Path", folder, "Comment", "StigGpoManager pre-import backup"));

        public void BackupGpo(string gpoId, string folder) =>
            Invoke("Backup-GPO", Gp("Guid", ToGuid(gpoId), "Path", folder, "Comment", "StigGpoManager backup before delete"));

        public void RemoveGpo(string gpoId) => Invoke("Remove-GPO", Gp("Guid", ToGuid(gpoId)));

        public List<GpoPermission> GetPermissions(string gpoId) =>
            Invoke("Get-GPPermission", Gp("Guid", ToGuid(gpoId), "All", new SwitchParameter(true)))
                .Select(p => new GpoPermission
                {
                    Trustee = Str(PSObject.AsPSObject(Prop(p, "Trustee")), "Name"),
                    TrusteeType = Str(PSObject.AsPSObject(Prop(p, "Trustee")), "SidType"),
                    Permission = Str(p, "Permission"),
                    Denied = Bool(p, "Denied"),
                }).ToList();

        public void SetPermission(string gpoId, string trustee, string trusteeType, string level) =>
            Invoke("Set-GPPermission", Gp("Guid", ToGuid(gpoId), "TargetName", trustee, "TargetType", trusteeType, "PermissionLevel", level, "Replace", new SwitchParameter(true)));

        public List<string> GetComputersUnder(string targetDn) =>
            Invoke("Get-ADComputer", P("Filter", "*", "SearchBase", targetDn, "SearchScope", "Subtree", "Server", Server, "Properties", new[] { "DNSHostName" }))
                .Select(c => Str(c, "DNSHostName") ?? Str(c, "Name")).Where(n => !string.IsNullOrEmpty(n)).ToList();

        public List<string> GetOrganizationalUnits() =>
            Invoke("Get-ADOrganizationalUnit", P("Filter", "*", "Server", Server))
                .Select(o => Str(o, "DistinguishedName")).Where(d => !string.IsNullOrEmpty(d))
                .OrderBy(d => d.Split(',').Length).ThenBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();

        public List<string> FindGroups(string nameContains) =>
            Invoke("Get-ADGroup", P("LDAPFilter", "(name=*" + EscapeLdap(nameContains) + "*)", "Server", Server))
                .Select(g => Str(g, "Name")).Where(n => !string.IsNullOrEmpty(n)).OrderBy(n => n).ToList();

        /// <summary>Seconds to wait for one computer before giving up on it.</summary>
        public int GpUpdateTimeoutSeconds { get; set; } = 60;

        /// <summary>
        /// Invoke-GPUpdate schedules gpupdate on the computer over RPC (Task Scheduler). Against a computer that is
        /// off or firewalled it can hang for minutes, so: first a quick TCP check of the RPC endpoint mapper (135,
        /// 3 s), then the cmdlet in its own runspace with a time limit. Runs in parallel across computers.
        /// </summary>
        public GpUpdateResult InvokeGpUpdate(string computer)
        {
            if (!PortOpen(computer, 135, 3000))
                return new GpUpdateResult { Computer = computer, Success = false, Message = "Not reachable (RPC port 135 did not answer within 3 s); skipped. Check it is on and the firewall allows remote scheduled tasks." };
            try
            {
                using (var rs = RunspaceFactory.CreateRunspace(GpUpdateSessionState()))
                {
                    rs.Open();
                    using (var ps = PowerShell.Create())
                    {
                        ps.Runspace = rs;
                        ps.AddCommand("Invoke-GPUpdate").AddParameter("Computer", computer).AddParameter("Force").AddParameter("RandomDelayInMinutes", 0).AddParameter("ErrorAction", "Stop");
                        var async = ps.BeginInvoke();
                        if (!async.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(GpUpdateTimeoutSeconds)))
                        {
                            try { ps.BeginStop(null, null); } catch { }
                            return new GpUpdateResult { Computer = computer, Success = false, Message = $"No answer within {GpUpdateTimeoutSeconds} s; skipped (it may still refresh at its next policy cycle)." };
                        }
                        ps.EndInvoke(async);
                        if (ps.HadErrors && ps.Streams.Error.Count > 0)
                            return new GpUpdateResult { Computer = computer, Success = false, Message = string.Join("; ", ps.Streams.Error.Select(e => e.ToString())) };
                    }
                }
                return new GpUpdateResult { Computer = computer, Success = true, Message = "Refresh scheduled" };
            }
            catch (Exception ex)
            {
                return new GpUpdateResult { Computer = computer, Success = false, Message = (ex.InnerException ?? ex).Message };
            }
        }

        private InitialSessionState _gpUpdateState;
        private InitialSessionState GpUpdateSessionState()
        {
            lock (_lock)
            {
                if (_gpUpdateState == null)
                {
                    _gpUpdateState = InitialSessionState.CreateDefault2();
                    _gpUpdateState.ImportPSModule(new[] { "GroupPolicy" });
                }
                return _gpUpdateState;
            }
        }

        private static bool PortOpen(string host, int port, int timeoutMs)
        {
            try
            {
                using (var c = new System.Net.Sockets.TcpClient())
                {
                    var t = c.ConnectAsync(host, port);
                    return t.Wait(timeoutMs) && c.Connected;
                }
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ host checks

        public bool ModuleAvailable(string name)
        {
            var r = Script("param($n) [bool](Get-Module -ListAvailable -Name $n)", P("n", name));
            return r.Count > 0 && r[0].BaseObject is bool b && b;
        }
    }
}
