# STIG GPO Manager

**Import DISA's quarterly GPO package, see where it meets your own GPOs, pilot it, push it.**

Drop in DISA's GPO package. The tool shows the updates for the DISA STIGs you already use and lets you
add new ones (Chrome, Office, Adobe ...). Every DISA GPO is imported as a new, versioned GPO and
compared with your **site GPOs** (every other GPO linked in the domain) using real Group Policy
precedence: for each setting both set, it shows the value machines get and why. Settings DISA would
override are one click from a fix. Then a pilot of a week or so, and a push to production. The old
version's links are turned off (not deleted) so roll back is one step, and every change is written to
an append-only audit log, shown as the **Change log**.

Built for air-gapped, accredited networks: no internet access, no telemetry, nothing downloaded at
run time and no third-party DLLs. It uses only what ships with Windows Server 2025 / Windows 11:
.NET Framework 4.8, Windows PowerShell 5.1 and the RSAT `GroupPolicy` / `ActiveDirectory` modules.

**[Download the latest release](https://github.com/casea1/STIGPush/releases)** (`StigGpoManager-Setup-<version>.exe`)

> Test a full update in a lab domain before production use. The same build works in both; only the
> configuration differs, and the setup wizard detects it for each domain.

![Home: DISA STIGs in use and site GPOs](docs/screenshots/01-home.png)

## Contents

- [Install](#install)
- [Using it each quarter](#using-it-each-quarter)
- [Site GPOs and precedence](#site-gpos-and-precedence)
- [Conflicts, exceptions and Enforced links](#conflicts-exceptions-and-enforced-links)
- [Central Store templates](#central-store-templates)
- [Rolling back](#rolling-back)
- [Settings reference](#settings-reference)
- [Where data lives](#where-data-lives)
- [Command line](#command-line)
- [How link order is decided](#how-link-order-is-decided)
- [Building from source](#building-from-source)
- [Status and limits](#status-and-limits)

## Install

1. Bring `StigGpoManager-Setup-<version>.exe` into the enclave through your approved transfer process.
   Check it against the SHA-256 published with the release.
2. Run it on the **PDC emulator** of each network (or a management server with RSAT). It installs to
   `C:\Program Files\StigGpoManager`, adds a Start menu entry (plus a **demo** entry that runs on a
   simulated domain), appears in **Programs and Features**, and optionally shows a status icon in the
   notification area at logon ("Pilot - day 4 of 7").
3. The first start opens the **setup wizard**. It detects the domain, PDC, OU tree, a pilot group, and
   one mapping per DISA GPO you already have linked (the **DISA STIGs in use**). Check each page and
   save. Nothing in AD is changed by setup. Home shows a short checklist until setup is complete.

The same setup file **upgrades** an installed copy, keeping the configuration, history and audit log.
Uninstalling keeps them too (they are audit evidence). Silent install: `StigGpoManager-Setup-<version>.exe /VERYSILENT /TASKS=tray`.

Requirements: Windows Server 2025 (DC or member with RSAT) or Windows 11 with RSAT; a member of
**Domain Admins**, running elevated (the tool asks for elevation); an existing Central Store.

The tool's own data (`WorkingFolder`) is ordinary files and does not replicate: include it in that
server's backups, or point it at an admin-only share. On an accredited network, sign the exe and the
setup file with your code-signing certificate if you have one, or add an AppLocker/WDAC hash rule.

## Using it each quarter

Nothing in Active Directory changes until you confirm it. Every change first opens a window that
lists exactly what will happen, including the before/after link order on each OU. Push and Delete
also make you type `PUSH` / `DELETE`.

**Home** lists the DISA STIGs in use (version, where linked, what the newest package brings, how many
settings overlap site GPOs and how many of those DISA overrides) and your site GPOs. Double-click a
STIG for its versions over time, overlaps and history.

| Step | What you do | Changes AD? |
|---|---|---|
| **Import** | Click **Import DISA package...** and pick the zip (paste the expected SHA-256 to compare). The tool lists **updates for STIGs you use** (ticked) and **new STIGs** in the package: tick one and choose its production and pilot OUs to start using it. Local Policy copies, versions already in AD and older ones are listed as not imported. Click **Import and compare with site GPOs**. | Backs up every GPO, updates the Central Store if the package has newer templates (by each template's revision; never downgrades), and creates the new GPOs. Never overwrites an existing GPO; links nothing. |
| **Compare** | Every setting a new DISA GPO and a site GPO both set, grouped by GPO: **Overridden by DISA** (machines get DISA's value), **Check** (a site list such as a user right replaces DISA's but lacks entries DISA requires), **New from DISA** (settings only DISA sets that are new or changed in this version), **Site GPO applies**. Each row says why (link order, OU depth, enforcement). Select a row and click **Fix...**. | Only if you fix something (see below). |
| **Pilot** | Click **Start pilot**. The day strip counts the pilot (7 days by default). Run gpupdate on the pilot machines, test, and add SCC / Evaluate-STIG results if your process needs them. **Log a problem** records what broke and which setting caused it; **Log and keep site value** also writes the value machines had into a site GPO. | Links the new GPOs to the pilot OUs (or production, filtered to the pilot group), below your site GPOs. |
| **Push** | When the pilot is over, click **Push** and type PUSH, then refresh policy on the listed computers. **Push early** is there if you need it. | Links the new GPOs to production, turns off the old version's links (kept for roll back), removes pilot links. |

**Fix** offers what fits the setting:
- **Link the site GPO above the DISA GPOs** on that OU (all its settings then win there);
- **Enforce** the site GPO's link;
- **Write the value** into a site GPO that already wins on that OU: security settings (user rights,
  security options, account policies) are copied in the GPO's `GptTmpl.inf` with its version bumped;
  Administrative Template settings are copied with `Set-GPRegistryValue`, found through the Central
  Store's ADMX files. The target GPO is backed up first, DISA GPOs are never edited, and the value is
  read back;
- **Add DISA's missing entries** to a site list (Check rows);
- **Leave it** (recorded in the change log).

**Old versions:** a DISA GPO's page has **Delete old versions...**. The version in use and the one
before it (your roll back) are always kept, and anything still linked; each one is backed up, then deleted.

**Things to know**
- **Matching uses the GPO names inside DISA's package**, not the computer you run on. DISA
  abbreviates differently between products ("WinSvr 2025 MS STIG Comp" vs "Member Server ...
  Computer"); mappings match either form.
- **Site GPOs inherited from a parent OU.** A GPO linked directly on a pilot OU beats GPOs inherited
  from its parent, so during an OU-based pilot a site GPO linked only on the parent OU loses on pilot
  machines. The tool warns about this. Link the site GPO to the pilot OU too, or use group-based pilot.
- **Single-DC domains.** Changes to the Domain Controllers OU require confirming a fresh system-state backup.
- Every screen can be tried on a simulated domain: Start menu > **STIG GPO Manager (demo)**, or `StigGpoManager.exe /demo`.

<details>
<summary>More screenshots</summary>

| | |
|---|---|
| ![](docs/screenshots/02-import-package.png) Import: updates and new STIGs | ![](docs/screenshots/03-compare.png) Compare with site GPOs |
| ![](docs/screenshots/04-fix-overridden.png) Fix a setting DISA overrides | ![](docs/screenshots/05-pilot.png) Pilot |
| ![](docs/screenshots/06-push.png) Every change is shown before it happens | ![](docs/screenshots/07-done.png) Pushed |
| ![](docs/screenshots/08-site-gpos.png) Site GPOs | ![](docs/screenshots/09-stig-detail.png) A DISA GPO over time |
| ![](docs/screenshots/10-change-log.png) Change log | ![](docs/screenshots/11-settings.png) Settings and domain checks |
| ![](docs/screenshots/12-central-store.png) Central Store | ![](docs/screenshots/13-add-templates.png) Add in-house templates |
| ![](docs/screenshots/18-conflicts.png) Conflicts, Enforced links, link order | ![](docs/screenshots/04-fix-overridden.png) Fix without Enforced |
| ![](docs/screenshots/14-setup-1.png) Setup: domain | ![](docs/screenshots/16-setup-3.png) Setup: DISA STIGs in use |

Screenshots are taken automatically on a Windows build machine in demo mode (`/screenshots`).
</details>

## Site GPOs and precedence

A **site GPO** is any GPO linked in the domain whose name is not a DISA GPO (the `DisaGpoPrefix`,
normally `DoD `, or any version of a STIG in use): `SITE - ALL - Bitlocker`, a wallpaper GPO, the
Default Domain Policy, and so on. No naming rule is needed, and the tool does not reorder them.

What machines get is read from Active Directory (`Get-GPInheritance`), the way Group Policy applies
it: enforced links first (the one nearest the domain root wins), then links on the OU itself in link
order, then those inherited from parent OUs, nearest first, stopping at blocked inheritance. For a new
version that is not linked yet, the tool works out the order it will have once linked (in place of the
version it replaces). OUs below a STIG's OU that have site GPOs of
their own are checked too. **Site GPOs** (top bar) lists each one with its settings, who else sets
them, and what machines get. Reports are cached by GPO and modification time, so reading again is quick.

## Conflicts, exceptions and Enforced links

**Conflicts** (top bar) reads every OU and lists every setting two GPOs set differently, with the GPO that
wins and the one that loses. Each conflict is typed:

| Type | When | Shown as |
|---|---|---|
| Expected: DISA wins | A DISA GPO beats the Default Domain Policy, the Default Domain Controllers Policy, or a site GPO linked at the domain root | grey |
| Expected: OU GPO wins | A site GPO linked on an OU beats a site GPO at the domain root (a planned, targeted override) | grey, both GPOs named |
| Approved deviation | An exception GPO beats a DISA GPO. The matching SCAP checks need an ISSM exception or POA&M | blue |
| Undocumented deviation | A site GPO without the exception tag replaces a DISA user rights list, audit setting or security option, or wins through an Enforced link it is not approved for | amber |
| Problem | An exception GPO or an OU site GPO loses to a DISA GPO, or a Default GPO beats a DISA GPO | red |

Each problem lists the setting, the winning and losing GPO and value, the OU, and the fixes in this
order: change the link order; put the setting in a site GPO linked on that OU above the DISA GPO; make it
an exception GPO with its CCB record. **Fix...** does any of these. DISA GPOs are never edited.

**An exception GPO is a site GPO whose comment starts with `EXCEPTION:`** (`ExceptionTag` in
config.json). **Fix > Make it an exception GPO** writes the tag and the CCB record into the comment.
Optionally list the GPOs that must carry the tag in `ExceptionGpos`; any of them without it is reported.

**Only exception GPOs may be Enforced.** The tool refuses to enforce the Default Domain Policy or the
Default Domain Controllers Policy (they must always lose to the DISA GPOs on their OU), DISA GPOs, and
any GPO without the tag. Before it enforces an exception, it lists every setting whose winner would
change and flags each one where a DISA GPO or a planned OU override would lose, or the new value is
weaker (any departure from DISA's value, a shorter password, a longer password age, a user rights list
missing STIG entries). For a tagged exception a weaker value is shown as an approved deviation. You type
`ENFORCE` to confirm.

The page also lists **every Enforced link** (approved only when the GPO is a tagged exception) and
**links out of order**. On each OU the expected order is exception GPOs, site GPOs, DISA GPOs, and the
Default GPOs last.

## Central Store templates

**Central Store** (top bar) lists every ADMX template with where it came from (a DISA package, an
in-house zip, or already there), its revision and date. **Add templates...** takes a zip (or folder) of
your own ADMX/ADML files, for example in-house tools, compares each file's `revision` with the store's
(file dates only when a revision is missing), backs up the whole store, and copies only what is new or
newer. A store copy that is newer is kept unless you tick it. No GPO is changed. Templates from DISA's
package are handled the same way during Import.

## Rolling back

**Roll back...** (after a push) or **Stop pilot...** (during the pilot) uses what the tool recorded,
not guesswork. Before the update first changed an OU, it saved that OU's link order. Rollback
re-enables the old version's links first, so no OU is left without a STIG GPO, then disables the new
version's links and restores the recorded order. Site GPOs still stay on top. It works after
the pilot or after the push, and from the command line:
`StigGpoManager.exe cli rollback --run <id> --whatif`, then `--yes`.

Without the tool, the run report's *Link changes* table lists every OU with its link order before and
after each change, so it can be undone by hand in GPMC.

## Settings reference

The setup wizard writes `%ProgramData%\StigGpoManager\config.json` (Administrators and SYSTEM only).
You rarely need to edit it by hand; if you do, problems are listed under **Health** with their line and column.

| Setting | Meaning |
|---|---|
| `Domain` | DNS name of the domain. Every target OU must be inside it, so a lab config can't run against production. |
| `TargetDC` | `auto-pdc` (default) sends every change to the PDC emulator; or a DC FQDN. |
| `ExceptionPrefix` | Optional, no longer needed: every GPO that is not a DISA GPO is a site GPO. |
| `DisaGpoPrefix` | Name prefix of DISA GPOs, normally `DoD `. |
| `WorkingFolder` | Run history, backups, reports, exceptions register and audit log. Local path or UNC. |
| `Language` | ADML language copied to the Central Store, e.g. `en-US`. |
| `PilotGroup` | Group for group-based pilot (mappings without pilot OUs). |
| `SoakDays` | Length of the pilot in days (the day strip, the tray, when Push opens). Default 14; 7 suits a weekly pilot. |
| `RequireScanGate` | Block Push until pilot scan results pass (open findings must be accepted exceptions). Default `true`. |
| `WriteGpoComment` | Write package, version and import date into each new GPO's comment. Default `true`. |
| `MigrationTable` | `auto` (default): when DISA's backups name groups from DISA's own domain (Domain Admins, Enterprise Admins...), the import maps them to this domain's groups with a migration table (shown in the Import confirmation, saved with the run). `none`: import unchanged. Or the path of a `.migtable` made in the GPMC Migration Table Editor. |
| `ExceptionTag` | Comment prefix that makes a site GPO an exception GPO (the only kind that may be Enforced). Default `EXCEPTION:`. |
| `ExceptionGpos` | Optional list of GPO names that must carry the exception tag; any without it is reported on Conflicts. |
| `CentralStorePath` | Only if the Central Store isn't at `\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`. |

Each **mapping** says how a DISA GPO is named and linked: `Match` (regex on the GPO name in DISA's
package), `NameTemplate` (new GPO name containing `{Version}`, e.g. `DoD WinSvr2025 MS STIG Comp {Version}`),
`ProdTargets`, `PilotTargets`, and optionally `PilotMode` (`OU`, `Group` or `None`). See
`config.sample.json` for a complete example. `StigGpoManager.exe cli detect [--save]` prints or saves
a detected configuration.

## Where data lives

```
%ProgramFiles%\StigGpoManager\StigGpoManager.exe
%ProgramData%\StigGpoManager\config.json        Administrators/SYSTEM only
<WorkingFolder>\
  audit.log                 append-only, one JSON object per line (who, what, target, result)
  exceptions.json           exceptions register (previous versions in exceptions-history\)
  runs\<runId>.json         one file per quarterly update: package hash, GPOs created, every link
                            change with before/after order, confirmations, scan results, gate
  runs\<runId>\scans\       imported scan results (evidence)
  backups\                  automatic backups: gpo-<stamp>\ (all GPOs, before every import),
                            site-<stamp>\ (a site GPO, before a Fix writes into it),
                            PolicyDefinitions-<stamp>.zip (Central Store, before it changes);
                            Settings > Back up all GPOs (or cli backup) adds gpo-<stamp>-manual\
                            with links.csv: every OU's link order, enabled and enforced state
  packages\  templates.json  cache\  reports\
```

A GPO backup holds a GPO's settings, not where it is linked; `links.csv` records that. Restore a GPO
with GPMC (**Restore from Backup**) or `Restore-GPO -Name "<name>" -Path <folder>`.

The run report (`cli report --run <id>`) collects it all for the SSP / POA&M: package and hash, GPOs,
every link change, confirmations, backups, scan evidence and gate outcome, and that update's audit entries.

## Command line

Run from an elevated console. Commands that change AD print their plan and act only with `--yes`
(or `--confirm PUSH` / `--confirm DELETE`); `--whatif` never acts. The exe is a Windows program, so in
PowerShell pipe its output to make the shell wait and set `$LASTEXITCODE`, e.g.
`& "C:\Program Files\StigGpoManager\StigGpoManager.exe" cli preflight | Out-Host`. That also works over
WinRM (`Invoke-Command`). Exit codes: 0 success, 1 error, 2 blocked or confirmation needed.

```
StigGpoManager.exe cli detect [--save]
StigGpoManager.exe cli preflight [--dcdiag]
StigGpoManager.exe cli load <zip> [--hash <sha256>]
StigGpoManager.exe cli backup
StigGpoManager.exe cli runs
StigGpoManager.exe cli central-store --run <id> --yes
StigGpoManager.exe cli import --run <id> --yes
StigGpoManager.exe cli review --run <id>
StigGpoManager.exe cli pilot --run <id> --yes
StigGpoManager.exe cli import-scan --run <id> --stage Pilot <files>
StigGpoManager.exe cli promote --run <id> --confirm PUSH
StigGpoManager.exe cli refresh --run <id> --yes
StigGpoManager.exe cli rollback --run <id> [--gpo "<name>"] --yes
StigGpoManager.exe cli cleanup [--delete "<name>" ... --confirm DELETE]
StigGpoManager.exe cli report --run <id>
StigGpoManager.exe cli version
```

## How link order is decided

**The tool never moves links you have ordered.** A new DISA version goes **directly above its previous
version** (taking its place); a new STIG goes directly above the first DISA GPO on that OU, or at the
bottom if the OU has none. Everything else keeps its order: a site GPO you put below the DISA GPOs on
purpose stays there. A site GPO only moves when you choose **Fix > Link above the DISA GPOs**. The
order is re-read after every change and verified, and an Enforced DISA link is reported. Link order 1
is the highest precedence: on one OU, the lower number wins.

## Building from source

On a connected machine with the .NET 8 SDK (NuGet supplies build-time reference assemblies only):

- `.\build.ps1` (Windows) or `./build.sh` (Linux/macOS, Microsoft's SDK build): runs the tests and
  builds `dist\StigGpoManager.exe`.
- The installer is built with [Inno Setup 6](https://jrsoftware.org/isinfo.php):
  `ISCC.exe /DAppVersion=1.0.0 /DAppVersionNum=1.0.0.0 packaging\installer\StigGpoManager.iss`.
- GitHub Actions does all of this on every push: unit tests on Windows, the exe, the installer, a
  silent install / upgrade / uninstall test, a launch check and the screenshots. Running the workflow
  by hand with a `release_tag` creates a draft release.

```
src/Core/   all logic, no UI: package discovery and triage, mapping, Central Store and ADMX index,
            GPO report diff, site GPO precedence and overlap analysis, writing settings into site
            GPOs (GptTmpl.inf, Registry.pol), link ordering, run state, audit and change log, scan
            parsers and gate, setup detection, and the workflow engine over the IGpoDirectory interface
src/App/    the exe: PowerShell gateway (the only code that calls GroupPolicy/AD cmdlets), WPF UI,
            setup wizard, tray, CLI, demo data
tests/      xUnit tests (111), including whole quarterly cycles against an in-memory AD
packaging/  Inno Setup script
```

## Status and limits

- **Not yet run against a real domain.** The logic and full quarterly cycles are tested against a
  simulated AD, and the exe and installer are built and exercised on Windows. The PowerShell/AD path
  needs a full lab quarter first: import, compare, fix one overlap of each kind, pilot, push, roll back
  and clean up, then check the change log and the site GPOs in GPMC.
- User rights and restricted groups are compared by member SID, so DISA reordering members or printing
  a SID instead of a name is not reported as a change. A replaced right your site GPO lacks an
  entry for is named with its SID.
- A package that holds the same GPO twice (it happens with Adobe) is resolved the same way every time:
  highest version, then newest backup, then folder path; the other copy is skipped and labelled.
- The review understands security settings (account policy, user rights, security options, restricted
  groups, services, audit), Administrative Templates, advanced audit and registry settings; other
  extensions (firewall, preferences) are compared item by item.
- DISA GPOs are never edited. A site GPO is changed only by a Fix you confirm (a link, enforcement, or
  one setting written after a backup of that GPO). The tool creates new GPOs from DISA's backups,
  links, orders, enables and disables them, sets security filtering for group pilots, and deletes old
  versions only when you ask.
- Writing a value covers security template settings (user rights, security options, account and
  Kerberos policy, event log, legacy audit, restricted group members) and registry-based settings
  (Administrative Templates found in the Central Store's ADMX, and registry settings). Anything else
  (advanced audit, preferences, scripts, firewall rules) is changed in GPMC; the Fix window says so.
