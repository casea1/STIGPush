using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace StigGpoManager.Core
{
    public sealed class ChangeLogRow
    {
        public DateTime Utc { get; set; }
        public string User { get; set; }
        /// <summary>Import, Pilot, Push, Roll back, Link, Templates, Decision, Other.</summary>
        public string Kind { get; set; }
        public string What { get; set; }
        public string Where { get; set; }
        public string Result { get; set; }
        public string Detail { get; set; }
        public string RunId { get; set; }
        public bool Failed => string.Equals(Result, "Failure", StringComparison.OrdinalIgnoreCase);
        public string WhenText => Utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>The audit log as people read it: changes only (reads and checks left out), newest first.</summary>
    public static class ChangeLog
    {
        private static readonly Dictionary<string, (string kind, string what)> Map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["LoadPackage"] = ("Import", "Loaded package"),
            ["AddStig"] = ("Import", "Added new STIG"),
            ["ImportGpo"] = ("Import", "Imported GPO"),
            ["SetGpoComment"] = ("Import", "Wrote GPO comment"),
            ["SetPermission"] = ("Pilot", "Set GPO permission"),
            ["NewLink"] = ("Link", "Linked GPO"),
            ["EnableLink"] = ("Link", "Enabled link"),
            ["DisableLink"] = ("Link", "Disabled link"),
            ["RemoveLink"] = ("Link", "Removed link"),
            ["SetLinkOrder"] = ("Link", "Changed link order"),
            ["Promote"] = ("Push", "Pushed to production"),
            ["Rollback"] = ("Roll back", "Rolled back"),
            ["RemoveGpo"] = ("Clean up", "Deleted old GPO"),
            ["BackupAllGpos"] = ("Backup", "Backed up all GPOs"),
            ["BackupCentralStore"] = ("Backup", "Backed up Central Store"),
            ["BackupGpo"] = ("Backup", "Backed up GPO"),
            ["CentralStoreNew"] = ("Templates", "Added template"),
            ["CentralStoreUpdated"] = ("Templates", "Updated template"),
            ["CentralStoreDowngrade"] = ("Templates", "Replaced newer template"),
            ["AddTemplate"] = ("Templates", "Added custom template"),
            ["SiteLink"] = ("Site GPO", "Linked site GPO above DISA"),
            ["SiteLinkEnable"] = ("Site GPO", "Enabled site GPO link"),
            ["SiteLinkMove"] = ("Site GPO", "Moved site GPO above DISA"),
            ["SiteEnforce"] = ("Site GPO", "Enforced site GPO link"),
            ["SiteUnenforce"] = ("Site GPO", "Removed enforcement"),
            ["SiteSetValue"] = ("Site GPO", "Wrote value into site GPO"),
            ["LeaveOverlap"] = ("Decision", "Left overlap as is"),
            ["TagException"] = ("Site GPO", "Marked as exception GPO"),
            ["PilotProblem"] = ("Pilot", "Logged a pilot problem"),
            ["CloseRun"] = ("Other", "Closed update"),
            ["SaveExceptionsRegister"] = ("Other", "Saved exceptions"),
            ["ConfirmSystemStateBackup"] = ("Backup", "Confirmed DC backup"),
            ["WriteMigrationTable"] = ("Import", "Wrote migration table"),
        };

        public static List<ChangeLogRow> From(IEnumerable<Dictionary<string, object>> entries)
        {
            var rows = new List<ChangeLogRow>();
            foreach (var e in entries)
            {
                var action = Json.GetString(e, "action");
                if (action == null || !Map.TryGetValue(action, out var m)) continue;
                DateTime.TryParse(Json.GetString(e, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t);
                var detail = Json.GetString(e, "detail");
                var target = Json.GetString(e, "target");
                var gpo = Field(detail, "gpo");
                rows.Add(new ChangeLogRow
                {
                    Utc = t.ToUniversalTime(), User = Json.GetString(e, "user"), Kind = m.kind,
                    What = gpo != null ? m.what + ": " + gpo : m.what, Where = LooksLikeDn(target) ? AppConfig.FriendlyOu(target) : target,
                    Result = Json.GetString(e, "result"), Detail = Json.GetString(e, "error") ?? detail, RunId = Json.GetString(e, "runId"),
                });
            }
            return rows.OrderByDescending(r => r.Utc).ToList();
        }

        private static bool LooksLikeDn(string s) => s != null && (s.StartsWith("OU=", StringComparison.OrdinalIgnoreCase) || s.StartsWith("DC=", StringComparison.OrdinalIgnoreCase) || s.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));

        /// <summary>Value of "key=value" in a "; "-separated detail string.</summary>
        public static string Field(string detail, string key)
        {
            if (string.IsNullOrEmpty(detail)) return null;
            foreach (var part in detail.Split(new[] { "; " }, StringSplitOptions.None))
                if (part.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) return part.Substring(key.Length + 1);
            return null;
        }

        public static string ToCsv(IEnumerable<ChangeLogRow> rows)
        {
            var sb = new StringBuilder("When,User,Kind,What,Where,Result,Detail\r\n");
            foreach (var r in rows)
                sb.Append(string.Join(",", new[] { r.Utc.ToString("o"), r.User, r.Kind, r.What, r.Where, r.Result, r.Detail }.Select(Csv))).Append("\r\n");
            return sb.ToString();
        }

        private static string Csv(string v)
        {
            v = v ?? "";
            if (v.Length > 0 && "=+-@\t\r".IndexOf(v[0]) >= 0) v = "'" + v;
            return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }
    }
}
