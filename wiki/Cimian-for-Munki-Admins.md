# Cimian for Munki Admins

Cimian is modelled on [Munki](https://github.com/munki/munki), so most of what you know
transfers. This page maps Munki concepts, tools, paths and pkginfo keys onto their Cimian
equivalents, then sets out — in detail — where Cimian deliberately behaves differently and
where it simply does not do what Munki does. Read the divergences before you port a repo:
several of them are silent, and a Munki habit applied to Cimian can produce a package that
looks correct and never works.

## Rosetta stone

| Munki | Cimian |
|---|---|
| `munkiimport` | [cimiimport](cimiimport) |
| `makepkginfo` | [makepkginfo](makepkginfo) |
| `makecatalogs` | [makecatalogs](makecatalogs) |
| `manifestutil` | [manifestutil](manifestutil) |
| `managedsoftwareupdate` | [managedsoftwareupdate](managedsoftwareupdate) |
| `repoclean` | [repoclean](repoclean) |
| `munki-pkg` | [cimipkg](cimipkg) |
| `iconimporter` | [iconimporter](iconimporter) |
| Managed Software Center | [Managed Software Center](Managed-Software-Center) |
| launchd agents and daemons | the `CimianWatcher` service plus an hourly scheduled task — see [How Cimian Runs](How-Cimian-Runs) |
| `/Library/Managed Installs/` | `C:\ProgramData\ManagedInstalls\` |
| `/Library/Preferences/ManagedInstalls.plist` | `C:\ProgramData\ManagedInstalls\Config.yaml` |
| `SoftwareRepoURL` | `SoftwareRepoURL` |
| `ClientIdentifier` | `ClientIdentifier` |
| `/Library/Managed Installs/manifests/`, `catalogs/`, `Cache/` | the same names under `C:\ProgramData\ManagedInstalls\` |
| `ManagedInstallReport.plist` | `InstallInfo.yaml` plus `reports\*.json` — see [Reporting Data Contract](Reporting-Data-Contract) |
| `/Library/Managed Installs/Logs/ManagedSoftwareUpdate.log` | `logs\YYYY-MM-DD\HHmm\install.log` |
| conditions scripts in `/usr/local/munki/conditions/` | `C:\ProgramData\ManagedInstalls\conditions\` |
| `SelfServeManifest` | `C:\ProgramData\ManagedInstalls\SelfServeManifest.yaml` |
| `.com.googlecode.munki.checkandinstallatstartup` | `C:\ProgramData\ManagedInstalls\.cimian.bootstrap` |
| `.pkg`, `.dmg`, `.app` | `.msi`, `.exe`, `.nupkg`, `.msix`/`.appx`, `.ps1` |
| bash scripts in pkginfo | PowerShell scripts in pkgsinfo |

## The repository

The tree is the one you know: `pkgsinfo/`, `pkgs/`, `catalogs/`, `manifests/`, `icons/`.
Metadata files are YAML rather than plists, and `makecatalogs` scans `.yaml` and `.yml` files, skipping any
name that starts with a dot.

A client can also read a repository served as XML plists in Munki's layout: set
`RepoFormat: plist` in its Config.yaml. The keys are still Cimian's, YAML stays the default,
the client's own cache stays YAML, and no Cimian tool writes plists. See
[Client Configuration](Client-Configuration).

Serving is the same idea and simpler: plain HTTP or HTTPS GETs at fixed paths, no server
component. Cimian supports HTTP Basic, a bearer token, and mutual TLS, and
`AdditionalHttpHeaders` adds fixed headers to every request, much like Munki's setting of the
same name. It does **not** support Windows Integrated authentication or
any storage-provider signed-URL scheme. A `file:///` folder on the computer itself works for
testing, as Munki's `file://` does; there is no UNC or network-share repo. See
[The Cimian Repository](The-Cimian-Repository) and
[Securing The Repository](Securing-The-Repository).

There is no repository plugin system. Munki's pluggable repo backends have no counterpart;
the repo is a directory that something serves over HTTP.

## Manifests

`catalogs`, `included_manifests`, `managed_installs`, `managed_updates`,
`managed_uninstalls`, `optional_installs`, `default_installs`, `featured_items` and
`conditional_items` all exist and mean what they mean in Munki. Includes nest to any depth,
cycles terminate, and a missing include is logged as a warning.

Two differences matter.

**Precedence between duplicate entries is by action rank, not by position.** Every
occurrence of a name across the whole tree collapses to one action, and the ranking is
`install > uninstall > update > optional > default > profile = app`, independent of the
order the manifests were read. You cannot demote an item in a child manifest.

**`default_installs` seeds Self Service once.** As in Munki, the first run that sees a
default install adds it to the device's self-service selections as an install request, and
never re-adds it after that, so a user who removes it in Managed Software Center keeps it
removed.

Full reference: [Manifests](Manifests).

## pkgsinfo keys that transfer

Installer arguments go in `installer.args`. `installer.arguments`, which the import tools write,
is read too when `args` is empty.

These behave as you expect: `name`, `display_name`, `version`, `description`, `category`,
`developer`, `icon_name`, `catalogs`, `requires`, `update_for`, `supported_architectures`,
`minimum_os_version`, `maximum_os_version`, `blocking_applications`, `unattended_install`,
`unattended_uninstall`, `force_install_after_date`, `precache`, `installs`,
`preinstall_script`, `postinstall_script`, `preuninstall_script`, `postuninstall_script`,
`installcheck_script`, `uninstallcheck_script`, `restart_action`, `installed_size`, and `OnDemand`.

`installed_size` is in kilobytes, as in Munki. With it, an item is deferred unless the download,
the installed size and 100 MB are free. Without it, twice `installer.size` must be free. Cimian's
import tools do not fill it in; add it by hand.

`installcheck_script` keeps Munki's polarity: **exit 0 means the install is needed**, a
non-zero exit means it is not. Note that this is the inverse of an Intune Win32 detection
script, so a script reused from there needs its polarity flipped.

`uninstallcheck_script` works the same way for removals: before a managed uninstall runs,
exit 0 means removal is needed and a non-zero exit skips it. Without one, the item's install
detection decides whether there is anything to remove.

`force_install_after_date` on `optional_installs` matches Munki 7. A deadline in the pkgsinfo
does not force-install a title that is only listed under `optional_installs`, and Managed
Software Center shows no "must be installed by" banner for it. When a user requests the title
in Self Service, the deadline is still not enforced until some version of it is installed;
after that it applies to updates as usual. A title on a managed install or update list keeps
its deadline. This follows `processInstall` in Munki 7's `updatecheck/analyze.swift`.

`OnDemand` is spelled in that exact PascalCase. It is the one key in the schema that is not
snake_case, and the spelling is load-bearing — `on_demand:` is not recognised.

`installable_condition` picks an item as Munki does: the highest version whose condition the
computer meets. One thing differs: a dependency whose condition is not met is skipped and the
item that requires it is still installed, where Munki does not install that item. See
[Conditions on a package](Conditional-Items#conditions-on-a-package).

Cimian adds keys Munki has no equivalent for: `minimum_cimian_version` (gate on the agent's
own version), `install_window` (a per-item time-of-day and weekday window),
`installer_timeout` (per-item, in **seconds**), `recurring` (re-run every session without
`OnDemand`'s never-installed semantics), `version_script` (stdout is taken as the installed
version), and `unused_software_removal_info`. See
[Supported pkgsinfo Keys](Supported-pkgsinfo-Keys).

## Where the payload and the hash live

The installer is described by an `installer:` block, which takes the place of Munki's
`installer_item_location`, `installer_item_hash` and `installer_item_size`. The client reads
those three only as a fallback where the block has no value:

```yaml
installer:
  location: apps/ExampleApp-1.2.0.msi
  type: msi
  hash: 0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0
  size: 41943040
```

`location` is relative to `pkgs/`, or an absolute `http(s)://` URL, in which case `pkgs/` is
bypassed. `hash` is **SHA-256** and is verified after every download and again before a
cached copy is reused.

`uninstaller` is a **list**, not a scalar, each entry carrying `type`, `command`,
`product_code`, `identity_name` and argument fields.

## Detection: `installs`, not receipts

There are no `receipts`. Detection is the `installs` array plus, for MSI packages, the
Windows Installer registration.

Entry types are exactly `file`, `directory`, `msi`, `msix` and `appx`. Munki's `plist`,
`application` and `bundle` types do not exist. An `msi` entry identifies the product by
`product_code` or `upgrade_code`; `msix`/`appx` by `identity_name`. An entry with no `type`
is inferred from whichever identity field it carries, and an entry with neither a type nor
any identity field is a hard error that marks the item as needing action — it does not
silently pass.

The decision cascade is longer than Munki's and the order is worth learning:
`OnDemand` → `installcheck_script` → `version_script` → `installs[]` → a `check:` block →
the `HKLM\SOFTWARE\ManagedInstalls\<Name>` receipt written by Cimian itself. See
[How Cimian Decides What Needs To Be Installed](How-Cimian-Decides-What-Needs-To-Be-Installed)
and [Installs Arrays](Installs-Arrays).

## Removal

There is no `uninstall_method` and no `uninstaller_item_location`. Whether an item can be
removed is derived: an item is uninstallable unless `uninstallable: false`, and only when it
offers at least one removal mechanism — a non-empty `uninstaller` list, an `uninstall_script`,
an MSI or EXE installer type, an `installs` MSI entry with a `product_code`, an `installs`
MSIX entry with an `identity_name`, or a `check.registry.name`. Any MSI is removable whether
or not a ProductCode is declared, because removal can fall back to the registry
`UninstallString`. See [Uninstalling Software](Uninstalling-Software).

Removal takes dependents with it as `processRemoval` does: installed items that require the item
go first, installed `update_for` items go with it, and the item stays if a dependent is a managed
install or is not removable. It differs in being more cautious: a refused item takes no dependent
with it, a dependent whose status check fails keeps the item, nothing unasked for is removed on a
run where a manifest could not be fetched, and neither automatic removal nor a user's removal takes
what a mandated item requires.

## Conditions

Conditional items exist and are evaluated once per run against a fact set, but **the
expression language is not NSPredicate**. It is a small purpose-built grammar:

```yaml
conditional_items:
  - condition: machine_type == "laptop" AND os_vers_major >= 11
    managed_installs:
      - ExampleBatteryTool
```

Operators are `==`, `!=`, `CONTAINS`, `DOES_NOT_CONTAIN`, `BEGINSWITH`, `ENDSWITH`, `LIKE`,
`IN`, the numeric comparisons, and the connectives `AND`, `OR`, `NOT` and `ANY`, with
parentheses for grouping. `LIKE` is an anchored, case-insensitive `*` and `?` wildcard match,
`IN` takes a list such as `domain IN ["A", "B"]` or `{"A", "B"}`, a single `=` means `==`, and
`conditional_items` nest. Several NSPredicate habits break here:

- `ANY` accepts only `==`, `!=` and `CONTAINS`.
- A value containing a space, a backslash, an asterisk or other punctuation must be quoted.
  Hyphens and dots are fine after the first character.
- Modifiers such as `[c]` and operators such as `MATCHES` or `BETWEEN` are not supported.
  Comparisons are always case-insensitive.
- A malformed condition never fails the run. It evaluates to `false` and the block simply
  never matches.
- An unknown fact name resolves to null, which compares equal to `""`. There is no
  undefined-fact error.

Fact names are Cimian's own — `hostname`, `serial_number`, `arch`, `os_version`,
`os_vers_major`, `domain`, `machine_type`, `machine_model`, `joined_type`, `date`,
`catalogs`, and a set of hardware facts. There is no `free_disk_space` fact. Admin-supplied conditions
work the way Munki's do: executables in `C:\ProgramData\ManagedInstalls\conditions\` whose
stdout lines are parsed as `key=value`, except that they are PowerShell, batch or EXE, each
gets 30 seconds, and a non-zero exit discards all of that script's output.

See [Conditional Items](Conditional-Items) and
[Conditional Facts Reference](Conditional-Facts-Reference).

## Where Cimian deliberately differs

**Catalog precedence is by version, not by catalog order.** In Munki, the order of
`catalogs:` in a manifest is the precedence order and the first catalog containing an item
wins. Cimian merges every catalog into one name-keyed map and keeps the **highest version**
regardless of which catalog it came from. Listing `Testing` before `Production` buys you
nothing; a higher version in `Testing` reaches every device whose manifest names both. This
is the single most consequential difference for anyone porting a promotion workflow. See
[Using Catalogs](Using-Catalogs) and [Promoting Between Catalogs](Promoting-Between-Catalogs).

**Configuration is YAML with PascalCase keys**, not a plist:

```yaml
SoftwareRepoURL: https://cimian.example.com/repo
ClientIdentifier: WORKSTATION-01
```

Unknown keys are ignored silently, so a snake_case key is accepted and does nothing. MDM
policy can set every engine setting under `HKLM\SOFTWARE\Policies\Cimian`, and an administrator
can set them per computer under `HKLM\SOFTWARE\Cimian\Settings`; Managed Software Center reads a
few more from the policy key for branding. See [Client Configuration](Client-Configuration).

**Logs are per-session directories, not one growing text file.** Each run writes
`logs\YYYY-MM-DD\HHmm\` containing `install.log`, `events.jsonl` and `session.json`, plus
aggregate JSON under `reports\`. See [Logging](Logging).

**The manifest fallback chain advances only on 404.** Cimian tries the client certificate
CN, then `ClientIdentifier`, then the machine name, then the BIOS serial, then `Orphaned`,
then `site_default`. Any non-404 failure — 401, 403, 500, a TLS error — aborts resolution
instead of falling through, deliberately, so that a server error cannot silently move a
device onto a catch-all manifest. A server that answers missing files with a login page or a
`403` breaks the chain. See [Client Identifier Resolution](Client-Identifier-Resolution).

**LoopGuard has no Munki counterpart.** Cimian detects packages that install successfully
and immediately report themselves as needing installation again, and suppresses them for a
window that escalates on repetition. It also probes for convergence straight after a first
install rather than waiting for a pattern to build. This changes what a broken package looks
like: instead of reinstalling forever, it stops and appears in
`reports\loop_suppressed.json`. See [Install Loop Prevention](Install-Loop-Prevention).

**A run is triggered by a flag file.** Writing `.cimian.bootstrap` or `.cimian.headless`
into `C:\ProgramData\ManagedInstalls\` causes the `CimianWatcher` service to start a run
within about ten seconds. Any MDM that can write a file can trigger a run. See
[How Cimian Runs](How-Cimian-Runs) and [cimitrigger](cimitrigger).

**Packaging is a first-class part of the toolchain.** [cimipkg](cimipkg) builds an MSI
directly from a project directory, and can also emit a Chocolatey-compatible `.nupkg` or an
`.intunewin`. The Cimian MSI itself is built by `cimipkg`.

**Apple Software Update integration has no analogue**, and neither does anything that
depends on it. Windows Update is not managed by Cimian.

## Where Cimian is behind

These are real gaps, not stylistic differences. Each one is something a Munki admin will
reasonably expect and not get.

**`supersedes` is not implemented in the client.** There is no supersession resolution
anywhere in the update engine. (`supersedes` in a `cimipkg` `build-info.yaml` is an
unrelated MSI packaging key.)

**`managed_profiles` and `managed_apps` do nothing.** Names listed there are recorded and
reported as externally managed, and no action of any kind is taken on them. See
[Managed Profiles And Managed Apps](Managed-Profiles-And-Managed-Apps).

**`makecatalogs` only warns.** Like Munki's it warns about a missing installer, and it also
warns about unknown or misspelled keys, unrecognised values and `requires` or `update_for`
targets that do not exist. It still publishes the item. It does not check version strings or
script contents. See [makecatalogs](makecatalogs#what-it-validates).

**`makecatalogs --hash_check` is slow.** It compares each payload's SHA-256 with
`installer.hash`, the same digest the client verifies, and so reads every payload in full. It
is off by default.

**A failed postflight changes nothing.** Postflight runs after check-only runs and after a run
that hits an unexpected error, as Munki's does, but a non-zero exit is only logged as a warning.
Preflight is stopped after 10 minutes and postflight after 15, so a hanging script delays a
run rather than blocking it forever. See [Preflight And Postflight Scripts](Preflight-And-Postflight-Scripts).

**`manifestutil` takes options, not subcommands, and has no interactive shell.** It covers
Munki's display, find, copy, rename, delete, catalog, included manifest and
move-to-uninstall commands. `conditional_items` are still edited by hand. See
[manifestutil](manifestutil).

**The proxy comes from a different place.** Both follow the system proxy unless
`IgnoreSystemProxies` is set. Cimian reads the `HTTPS_PROXY` and `NO_PROXY` environment
variables first, then the Windows proxy settings of the SYSTEM account. See [Client Configuration](Client-Configuration#proxy).

## Worth porting back to Munki

What Cimian has that Munki could use. Each row was checked against the code of both projects
(Munki `main` on 2026-12-24). Effort is a guess: small is one function, medium is one new
component, large touches the whole run.

| Cimian feature | Where it lives | Munki today | Effort |
|---|---|---|---|
| [LoopGuard](Install-Loop-Prevention): stops reinstalling a package that never reports as installed, and tries again when its pkgsinfo changes | `shared/core/Services/LoopGuard.cs`; `loop_fingerprint` in `makecatalogs` | Reinstalls it on every run | Medium |
| [Session logs](Logging): one folder per run, with `events.jsonl` and `session.json` for reporting tools | `shared/core/Services/SessionLogger.cs` | One text log for all runs, plus a report plist per run | Medium |
| `install_window`: hours and weekdays when a package may install, ignored once `force_install_after_date` has passed | `managedsoftwareupdate` | No such key | Medium |
| [Provisioning mode](Supported-pkgsinfo-Keys): ignores `install_window` until a new device has everything in its manifest | `shared/core/Services/ProvisioningMode.cs` | Not needed until `install_window` exists | Small |
| Installer timeout: stops an installer that hangs, with a limit per package or for the device | `InstallerTimeout`; `RunProcessWithTimeoutAsync` in `InstallerService.cs` | External scripts such as preflight have a timeout. Packages and their `preinstall_script` and `postinstall_script` do not | Medium |
| Manifest fallback only on a 404: a server error stops the run instead of moving the device to `site_default` | `ManifestService.cs` | With no `ClientIdentifier` set, any error moves on to the next name | Small |
| Headers over HTTPS only: `AdditionalHttpHeadersHttpsOnly` keeps the repository password out of plain HTTP requests | `HttpsOnlyHeadersHandler.cs` | Sends `AdditionalHttpHeaders` to any URL | Small |
| Duplicate check: warns about two items in one catalog that a client cannot tell apart | `cli/makecatalogs/Services/CatalogBuilder.cs` | `makecatalogs` does not check | Small |
| [Variables](Introduction-To-pkgsinfo-Files#variables): a value used several times in a pkgsinfo is written once, and `makecatalogs` fills it in. [Shared templates](Introduction-To-pkgsinfo-Files#shared-templates) let many packages, such as one per printer, use one definition | `shared/core/Services/PkgsInfoVariables.cs` | No such key. AutoPkg recipes can fill in values before the import | Small |

**Icons.** `makecatalogs` records `icon_hash` as Munki's does, and a client whose copy matches
does not ask the server about that icon. Run `makecatalogs` after changing an icon.
[iconimporter](iconimporter) writes one icon per item, where Munki's numbers several when a
package holds several applications.

## Porting a repo: the short version

1. Convert pkginfo plists to YAML, dropping `receipts`, `uninstall_method`,
   `installer_item_location`, `installer_item_hash` and `installer_item_size`, and moving the payload details into the `installer:` block.
2. Replace macOS installer payloads with Windows ones and set `installer.type`.
3. Rewrite `installs` entries to `file`, `directory`, `msi`, `msix` or `appx`.
4. Translate scripts from bash to PowerShell. Exit-code contracts are unchanged.
5. Rewrite conditions, `installable_condition` included, from NSPredicate into Cimian's grammar, and re-check every
   comparison against a list and every unquoted value.
6. Rebuild catalogs and confirm each key you rely on actually appears in the generated
   catalog before you trust it.

Work through [Demonstration Setup](Demonstration-Setup) once on a throwaway repo before
porting anything real, then use [Installing Software](Installing-Software) as the routine
workflow.

## See also

- [Demonstration Setup](Demonstration-Setup)
- [Installing Software](Installing-Software)
- [The Cimian Repository](The-Cimian-Repository)
- [Manifests](Manifests)
- [Using Catalogs](Using-Catalogs)
- [Supported pkgsinfo Keys](Supported-pkgsinfo-Keys)
- [How Cimian Decides What Needs To Be Installed](How-Cimian-Decides-What-Needs-To-Be-Installed)
- [Conditional Items](Conditional-Items)
- [Client Configuration](Client-Configuration)
- [Install Loop Prevention](Install-Loop-Prevention)
- [Glossary](Glossary)
