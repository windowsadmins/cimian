# Uninstalling Software

Removal in Cimian is weaker and less uniform than installation, and it fails quietly in several
places. This page covers how an item gets queued for removal, everything that decides whether the
client considers it removable at all, how the removal mechanism is chosen, what
`managed_uninstalls` can and cannot undo, and how to diagnose an item that refuses to go away.

## How an item gets queued for removal

Five paths put an item on the removal list:

- **`managed_uninstalls` in a manifest.** The normal, explicit route. See [Manifests](Manifests).
- **A conditional item's `managed_uninstalls`.** Same semantics, evaluated per device.
- **A user's removal request in Managed Software Center**, merged in from the self-serve
  manifest.
- **Automatic removal**, when enabled in client configuration. Anything with a `ManagedInstalls`
  receipt that is no longer named by any manifest, is still present in a loaded catalog, and is
  removable gets queued.
- **Stale-usage removal**, when an item declares `unused_software_removal_info` and
  `unattended_uninstall: true` and the device's usage data shows nobody has run it inside the
  threshold.

All five then go through the same removal machinery, and each can take other items with it: see
[What goes with an item](#what-goes-with-an-item).

A `managed_uninstalls` item is only queued while it is still present. If the pkgsinfo has an
`uninstallcheck_script`, that decides (exit 0 means removal is needed); otherwise the install
detection does, and an item it reports as not installed is skipped rather than removed again
every run. A copy at another version than the catalog's still counts as installed, except
where an `installcheck_script` decides. A detection error also skips removal for that run. See
[Scripts In pkgsinfo](Scripts-In-pkgsinfo).

### Manifest precedence beats intent

Manifest items are deduplicated by name across the whole include tree, and the action ranking is
fixed:

```
install > uninstall > update > optional > default > profile = app
```

**If any manifest in the tree lists the item in `managed_installs`, it will never be uninstalled**,
however many manifests list it in `managed_uninstalls`. This is the single most common reason a
removal appears to do nothing. Remove it from the install list first.

A self-serve removal request is honoured only for an item the device is offered through
`optional_installs` or `default_installs`. It is discarded — logged, not honoured — when the
server side lists that name under `managed_installs` or as a profile or app entry. Admin policy
always wins over a user's Remove button.

`minimum_os_version` and `maximum_os_version` gate installs and updates but are **deliberately
exempt for uninstalls**, so an item that has become unsupported on a device can still be removed
from it.

## What makes an item removable

Before anything else happens, the client asks whether the item is uninstallable at all. It is
removable when `uninstallable` is not false **and at least one** of the following is true:

- an `uninstaller:` entry is declared;
- `check.registry.name` is set;
- `installer.type` is `exe`;
- `installer.type` is `msi`;
- an `installs[]` entry of type `msi` carries a non-empty `product_code`;
- `uninstall_script` is non-blank;
- an `installs[]` entry of type `msix` or `appx` carries a non-empty `identity_name`.

`uninstallable` defaults to **true**, so most items are removable without saying anything. Setting
`uninstallable: false` **overrides every clause above** — a package with a fully declared
`uninstaller:` block and `uninstallable: false` is not removable, full stop.

Two consequences worth stating plainly:

- **Any MSI is removable with or without a declared ProductCode.** The client can recover the GUID
  from the Windows uninstall registry. You do not have to restate a GUID the system already knows.
- **A script-only package (`nopkg`, `script`, `ps1`) normally needs `uninstall_script` or an
  `uninstaller:` entry.** Without either there is no mechanism and the item is not removable.
- **An MSIX/APPX `installs[]` entry without `identity_name` does not count.** The client cannot
  synthesize a removal from it.

### The silent drop

When an item is listed in `managed_uninstalls` but is not removable, **it is discarded with no
error, no warning and no status line**. It does not appear as failed; it simply never shows up in
the removal table. `items.json` still reports such an item as `Removed`, so that status does not
prove it is gone. If a removal seems to be ignored entirely, check removability first.

Automatic removal is better behaved: it logs `AutoRemove: skipping <name> (not uninstallable)` and
`AutoRemove: skipping <name> (not in catalog)`.

### `check.registry.name` is a trap

`check.registry.name` makes an item pass the removability test, but there is **no removal path
that it enables**. The mechanism selection below only falls back to the registry uninstall entry
when `installer.type` is `exe` or `msi`. An item that is removable *only* because it sets
`check.registry.name` reaches the uninstaller and fails with `No uninstaller defined`. Give such
an item a real `uninstall_script` or an `uninstaller:` block.

## How the removal mechanism is chosen

Resolved in this order; the first match wins.

**1. A declared `uninstaller:` entry.** `uninstaller` is a **list**; only the first entry is used.
Dispatch is on its `type`:

| `uninstaller[0].type` | What runs |
|---|---|
| `msi` | `msiexec.exe /x <product_code> /qn /norestart` plus the entry's switches, flags and args |
| `exe` | the entry's `command`, with its composed arguments |
| `powershell` / `ps1` | the entry's `command`, executed as PowerShell script text |
| `msix` / `appx` | provisioned and per-user package removal by identity |
| anything else | falls through to the `msi` handler |

An `msi` uninstaller entry with no `product_code` fails. An `exe` entry with no `command` fails.


**2. `uninstall_script`**, when no `uninstaller:` block is declared. Run as inline PowerShell; a
non-zero exit fails the removal. See [Scripts In pkgsinfo](Scripts-In-pkgsinfo).

**3. A synthesized uninstaller**, in this order:

- an MSI ProductCode taken from an `installs[]` entry of type `msi`, falling back to the legacy
  `installer.product_code`;
- otherwise an MSIX/APPX identity taken from an `installs[]` entry of that type;
- otherwise, **only when `installer.type` is `exe` or `msi`**, the product's own uninstaller from
  the Windows uninstall registry.

The registry fallback resolves the Add/Remove Programs entry by `display_name`, or by `name` when
there is no `display_name`, exact match first and then a `DisplayName` that contains it, across
both the 64-bit and 32-bit views. It prefers
`QuietUninstallString` over `UninstallString`. An `msiexec` string is normalised — `/I` is
rewritten to `/X` and `/qn /norestart` is forced. For a non-quiet string it **guesses** the
silent switch: an uninstaller named `unins###.exe`
(Inno Setup) gets `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`, and anything else gets `/S` on the
assumption that it is NSIS. That guess is wrong for some vendors and there is no way to tell in
advance; declare an `uninstaller:` block when you know the switches.

MSI removal treats exit code **1605** (unknown product) and **1614** (product already uninstalled)
as success — the product is already gone, which is the desired end state.

## What goes with an item

Removing an item also removes what is installed and depends on it, as Munki does. No manifest has
to name these items.

- **Items that require it.** Every catalog item whose `requires` names the item and that is
  installed is removed first, and so on down the chain. A `requires` entry with a version counts
  only when it names the version being removed, either the catalog's or the installed one.
- **Updates for it.** Every installed catalog item whose `update_for` names the item is removed
  with it, before it.

Installed is decided by the dependent's own status check: its `uninstallcheck_script`, or the
usual install detection. An item with nothing to check counts only when Cimian recorded installing
it, and an `OnDemand` item never counts.

The item is **not removed** when:

- it is listed in `managed_installs`, or a managed install requires it;
- something installed that requires it is listed in `managed_installs`, is not removable, or
  cannot be checked;
- a manifest could not be fetched this run, and something installed that was not itself asked to
  be removed by `managed_uninstalls` requires or updates it. The next run tries again. A user's
  Self Service removal waits altogether on such a run, and the request is kept;
- something that has to go first fails to uninstall, or is deferred by an install window, a
  blocking application or an active user. It waits until that one is gone.

An update that is not removable, or is itself listed to be installed, stays installed and does not
hold the item back.

Which installs hold an item depends on where the removal came from. Against `managed_uninstalls`
only `managed_installs` does, so a dependent that is only in `managed_updates` or chosen in Self
Service is removed. A user's removal request is refused while any install needs the item, and
automatic and unused-software removal never take what a listed item requires. Neither of those
two ever takes what an administrator's `managed_installs`, `managed_profiles` or `managed_apps`
entry requires, even where this computer does not meet that item's OS, agent version or
`installable_condition`.

When the removal is refused while planning, nothing is removed on its behalf. A removal that
fails or is deferred later can still leave items that were due to go first already gone. While an item is
being removed, or is in `managed_uninstalls`, a Self Service or `managed_updates` item that
requires it is not installed and reports `Pending` with the reason.

Each item removed this way has its own result in `items.json`, with `status_reason_code`
`removed_dependent` or `removed_update`. A refused removal reports `Warning` with
`removal_blocked` and the reason.

## Removing from Managed Software Center

Remove does not queue anything until the user has seen what goes with the item:

- **Other items go with it.** A dialog names them by display name, with **Remove** and
  **Cancel**.
- **The removal would be refused**, because an install needs the item or something that
  requires it cannot be removed. A dialog names what needs it and no removal is offered.
- **Nothing else goes.** The removal is queued with no extra dialog.

`managedsoftwareupdate` works this out with the
same rules as the removal itself and writes it on the item's `optional_installs` record in
`InstallInfo.yaml`, as `removal_also_removes`, `removal_blocked` and `removal_needed_by`, so the
signed-in user needs no elevation. It is as current as the last run: something installed or
chosen since then is not in the list until the next run. The removal run itself always applies
the rules to the device as it is then.

## What runs around the removal

1. Whatever has to go first, as above.
2. `blocking_applications` are rechecked immediately before the removal. A running blocker skips
   it for this run. See [Blocking Applications](Blocking-Applications).
3. `preuninstall_script`, if present. A non-zero exit aborts the removal.
4. The removal itself.
5. `postuninstall_script`, **only if the removal succeeded**. A non-zero exit is a warning only.
6. The item's `ManagedInstalls` receipt is deleted.
7. If the removal came from a user request, the name is dropped from the self-serve manifest so it
   is not re-queued every run.

`restart_action` applies to removals as well as installs. In an `--auto` run with an active user,
an item is only removed when `unattended_uninstall: true` **and** its `restart_action` would not
reboot or log the user out; otherwise it is deferred and reported as `Pending`.

## What `managed_uninstalls` can and cannot undo

**It can:** run the product's own uninstaller, `msiexec /x` an MSI, remove a provisioned MSIX for
the device and per-user copies, run your `uninstall_script`, and delete Cimian's own receipt so
the item stops being reported as installed.

**It cannot:**

- Undo anything a `postinstall_script` did. Registry values, scheduled tasks, firewall rules,
  files written outside the installer's own payload, service registrations and per-user
  configuration all survive unless you write a `postuninstall_script` or `uninstall_script` that
  removes them. Vendor uninstallers routinely leave configuration behind by design.
- Reverse a `default_installs` entry meaningfully — a default install is a one-shot, so removing
  it is honoured, but nothing prevents a later re-install if the item moves back onto an install
  list.
- Beat an `install` action elsewhere in the manifest tree. See the precedence ladder above.
- Undo something installed by a different mechanism unless that mechanism left an Add/Remove
  Programs entry the registry fallback can find, and the item's `installer.type` is `exe` or
  `msi`.
- Remove an item that is no longer in any catalog the device loads. See below.
- Guarantee that removal has *happened*. The outcome is the uninstaller's exit code, not a
  re-check. There is no post-removal verification pass.

## When the original payload is gone

Removals **never download the installer payload**. The client drives them from the ProductCode,
the ARP entry, the MSIX identity or your script, all of which live on the device. Deleting an old
installer from `pkgs/` therefore does not break removal.

What does break removal is deleting the **pkgsinfo**. The item is looked up in the loaded catalog
by name; if it is not there, the client logs `Item not in catalog: <name> (action: uninstall)` at
detail level and skips it, so nothing is removed. To
retire a title, keep its pkgsinfo published in a catalog the device loads and move the name into
`managed_uninstalls`. Only remove the pkgsinfo once every device has reported the removal.

An `uninstaller:` entry of type `exe` whose `command` points at a path under the product's own
install directory is also fragile: if a partial or corrupted install left that file missing, the
removal fails with nothing to fall back on.

## Diagnostics: "the item will not uninstall"

Work down this list.

**1. Is anything else claiming it?** Search the whole manifest include tree for the name. An
`install` in any manifest beats an `uninstall` in every manifest. Also check conditional items —
a condition that matched today may not have matched when you last looked.

```
managedsoftwareupdate --checkonly -vv
```

The removal table lists what is actually queued for removal. If the name is not there, the
decision was made before removal ever started.

**2. Is it removable?** Read the pkgsinfo against the clause list above. `uninstallable: false`,
a `nopkg` item with no `uninstall_script`, or an MSIX `installs[]` entry with no `identity_name`
all produce a silent drop with no message at all.

**3. Is a blocker running?** Look for `Deferred: <name> ... (blocking applications running: ...)`.
A process in **any** session, including another user's disconnected session, counts.

**4. Is it an `--auto` deferral?** In an automatic run with an active user, a removal needs
`unattended_uninstall: true` and a `restart_action` that would not interrupt. The item reports
`Pending` rather than failing.

**5. What did the uninstaller actually say?** Run the removal alone and read the output:

```
managedsoftwareupdate --item ExampleVendorSuite -vv
```

`No uninstaller defined` means mechanism selection found nothing — most often the
`check.registry.name` trap, or an `msi`/`exe` type that was expected but is actually `nopkg`.

**6. Does the ARP entry exist and is it findable?** The registry fallback matches on
`display_name` (or `name` without one), exact then substring, so a pkgsinfo `name` of
`ExampleVendorSuite` with no `display_name` will not match a DisplayName of `Example Vendor Suite`. Set `display_name` to the string that
actually appears in Add/Remove Programs.

```powershell
$paths = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
)
foreach ($p in $paths) {
    Get-ChildItem $p -ErrorAction SilentlyContinue | ForEach-Object {
        $r = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
        if ($r.DisplayName -like '*Example Vendor*') {
            [pscustomobject]@{
                Key             = $_.PSChildName
                DisplayName     = $r.DisplayName
                DisplayVersion  = $r.DisplayVersion
                UninstallString = $r.UninstallString
                QuietUninstall  = $r.QuietUninstallString
            }
        }
    }
}
```

**7. Is the guessed silent switch wrong?** If the uninstaller launches and the removal hangs or
returns an odd exit code, the inferred `/S` or `/VERYSILENT` is probably not what this vendor
wants. Declare the switches explicitly:

```yaml
uninstaller:
- type: exe
  command: 'C:\Program Files\Example Vendor\Suite\uninstall.exe'
  switches:
  - quiet
  - norestart
```

**8. Is something that depends on it in the way?** Look for `Will not remove <name>:` in the run
log. It names the item that holds it. See [What goes with an item](#what-goes-with-an-item).

**9. Did it come back?** An item that removes cleanly and reappears next run is being re-queued by
an install action, by `default_installs`, or by another item's `requires`. See
[Dependencies And Update Chains](Dependencies-And-Update-Chains).

## See also

- [Scripts In pkgsinfo](Scripts-In-pkgsinfo)
- [Supported pkgsinfo Keys](Supported-pkgsinfo-Keys)
- [Manifests](Manifests)
- [Blocking Applications](Blocking-Applications)
- [Dependencies And Update Chains](Dependencies-And-Update-Chains)
- [Optional Installs And Self Service](Optional-Installs-And-Self-Service)
- [Troubleshooting](Troubleshooting)
- [Item Status Reference](Item-Status-Reference)
