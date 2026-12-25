# repoclean

`repoclean` prunes a Cimian repository: it finds superseded versions of packages
and installer files that no pkgsinfo refers to, reports them, and — only when you
ask it to — deletes them. It is a dry run by default. This page covers the
options, exactly what it considers prunable, what it never touches, and how to run
it without losing something you needed.

## Synopsis

```
repoclean --repo-url <path> [--keep <n>] [--show-all] [--auto] [--remove] [-V]
```

`repoclean` has no subcommands.

## Options

| Option | Aliases | Argument | Default | Effect |
|---|---|---|---|---|
| `--repo-url` | `-r` | path | — (required) | Path to the repo. |
| `--keep` | `-k` | integer | `2` | Versions of each package to keep. |
| `--show-all` | `-a` | — | off | List every package, not only those with deletions. |
| `--auto` | `-y` | — | off | With `--remove`, delete without prompting. |
| `--remove` | `--delete` | — | off | Actually delete. Without it, nothing is written. |
| `-V` | — | — | — | Print `repoclean version <n>` and exit. |
| `--version` | — | — | — | Print the build version and exit. |
| `--help` | — | — | — | Print usage and exit. |

`--repo-url` is required despite its name — it takes a filesystem path, local or
UNC, not an HTTP URL. `repoclean` never reads
`%ProgramData%\ManagedInstalls\Config.yaml`, so there is no configured default
and no way to omit the path.

`--keep` must be at least 1. A value below that stops the run with
`Error: --keep value must be a positive integer`. `--keep 1` keeps only the
newest version of each package.

## Dry run is the default

Without `--remove`, `repoclean` reads the repo, prints everything it would delete,
and exits without writing anything. It ends with:

```
Run with --remove to actually delete these items.
```

With `--remove` and without `--auto`, it asks twice before deleting:

```
Delete pkginfo and pkg items marked as [to be DELETED]? WARNING: This action cannot be undone. [y/N]
Are you sure? This action cannot be undone. [y/N]
```

Each prompt times out after 30 seconds and aborts if nothing is typed, so a
`--remove` run left unattended does nothing rather than deleting. Anything other
than an answer starting with `y` aborts as well.

`--auto` skips both prompts, which is what makes `--remove --auto` suitable for a
scheduled job — and what makes it the only form that can delete files with nobody
watching.

## What it does

1. Reads every file in `<repo>\manifests` and collects the item names listed under
   `managed_installs`, `managed_uninstalls`, `managed_updates`, `optional_installs`,
   `default_installs` and `featured_items`, including those inside `conditional_items`.
2. Reads every `.yaml`, `.yml` and `.json` file in `<repo>\pkgsinfo`, including name, version,
   installer and uninstaller locations, `requires`, `update_for` and `catalogs`.
3. Lists every file under `<repo>\pkgs`.
4. Groups the pkgsinfo items and sorts each group newest version first. Items share a group
   when they have the same `name`, `catalogs`, `supported_architectures`,
   `minimum_cimian_version`, `minimum_os_version`, `maximum_os_version` and
   `installable_condition`.
5. Marks for deletion everything past the newest `--keep` versions in each group
   that is not otherwise protected, and marks every file in `pkgs\` that no
   pkgsinfo refers to as orphaned.
6. Prints the plan and the space it would recover. If `--remove` was given and
   you confirm, deletes and then rebuilds the catalogs.

Files and folders whose names start with a dot are skipped.

If any manifest or pkgsinfo cannot be read, or a pkgsinfo has no `name` or `version`,
`repoclean` prints the plan, lists those files, deletes nothing and exits 1, on a dry run too.

Version ordering normalises each version string by replacing everything that is
not a digit or a dot with a dot, then compares the first four numeric components.
Versions that are not basically numeric will not sort the way you expect, so check
the printed order before deleting.

## What it considers prunable

**Superseded pkgsinfo items.** Within a package group, versions past the newest
`--keep` are marked `[to be DELETED]`. The pkgsinfo file itself is deleted, and so
are its installer and uninstaller payloads under `pkgs\` — unless another kept
version references the same payload file, in which case the payload stays.

**Orphaned payloads.** Any file under `<repo>\pkgs` that no pkgsinfo installer or
uninstaller location points at is listed under "The following packages are not referred to by
any pkginfo item" and is deleted on a `--remove` run. Paths are compared without regard to
case or slash direction.

Orphans are not protected by `--keep`. Anything in `pkgs\` that is not currently
referenced goes, regardless of how new it is or how many versions exist. This is
the part of `repoclean` most likely to surprise you — read the orphan list on the
dry run every time.

## What it never touches

- **The newest `--keep` versions** of every group. A package no manifest
  references is annotated `[not in any manifests]` but is still pruned only to
  `--keep` versions, never removed entirely.
- **A version pinned in a manifest** (`ExampleApp-1.2.3`), shown as `(REQUIRED by a manifest)`.
- **A version named in another item's `requires`**, shown as
  `(REQUIRED by another pkginfo item)`.
- **Manifests and icons**, and anything else outside `pkgsinfo\`, `pkgs\` and `catalogs\`.
  `catalogs\` is rewritten by the rebuild that follows a deletion.

## Sample output

A dry run over a small repo:

```
Repository Cleaner
==================
Repository: C:\CimianRepo
Mode: Dry run (no changes)
Keep versions: 2

Using repository: C:\CimianRepo
Analyzing manifest files...
Analyzing pkginfo files...
Analyzing installer items...
name: ExampleApp
catalogs: Production
[not in any manifests]
versions:
    2.1.0
    2.0.4
    1.9.8 (pkgsinfo\apps\ExampleApp-1.9.8.yaml) [to be DELETED]
    1.9.1 (pkgsinfo\apps\ExampleApp-1.9.1.yaml) [to be DELETED]

name: ExampleUtility
catalogs: Production
[not in any manifests]
versions:
    3.0.0
    2.7.2
    2.7.0 (pkgsinfo\utils\ExampleUtility-2.7.0.yaml) [to be DELETED]

The following packages are not referred to by any pkginfo item:
	apps/example/ExampleApp-1.8.0.msi

Total pkginfo items:     128
Item variants:           47
pkginfo items to delete: 3
pkgs to delete:          3
pkginfo space savings:   14.6 KB
pkg space savings:       141.2 KB
                         (Unknown additional pkg space savings from 1 orphaned pkgs)

Run with --remove to actually delete these items.
```

Only packages with something to delete are shown; `--show-all` adds the rest.
"Item variants" is the number of package groups, which is usually lower than the
number of pkgsinfo files. "pkg space savings" is taken from the sizes recorded in the
pkgsinfo being deleted; check the payload files themselves if the figure matters.

A `--remove` run prints one line per file:

```
Removing pkgsinfo\apps\ExampleApp-1.9.8.yaml
Removing pkgs\apps/example/ExampleApp-1.9.8.msi
```

Failures to delete an individual file are printed as
`Error removing <path>: <message>`, the run continues, and the exit code is 1.

After deleting, `repoclean` prints `Rebuilding catalogs at <path>...` and writes the catalogs
with the same code [makecatalogs](makecatalogs) uses.

## Running it safely

Start with a plain dry run and read all of it, particularly the orphan list:

```
repoclean --repo-url C:\CimianRepo
```

Widen the retention window if the default is tighter than your rollback policy,
and confirm the plan again:

```
repoclean --repo-url C:\CimianRepo --keep 4
```

When the plan is what you want, repeat it exactly with `--remove` added, and
answer both prompts:

```
repoclean --repo-url C:\CimianRepo --keep 4 --remove
```

The catalogs are rebuilt as part of that run. Publish them as you would after
[makecatalogs](makecatalogs).

Two habits are worth keeping. Take a backup or a version-control commit of the
repo before the first `--remove` on it — deletions are immediate and there is no
undo.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | A completed dry run, nothing to delete (`No items found for deletion.`), an aborted confirmation, or a deletion and catalog rebuild that succeeded. |
| 1 | `--repo-url` is missing, `--keep` is below 1, the path does not exist or has no `pkgsinfo` directory, a manifest or pkgsinfo could not be read, a file could not be deleted, the catalog rebuild failed, or an error stopped the run. |

## Limitations

- Every file in `manifests\` must parse, so a stray README or editor backup there stops the run.
- A version pinned by `requires` or a manifest is matched on the exact version string.
- Listing a package in a manifest without a version does not protect its older versions.

## See also

- [The Cimian Repository](The-Cimian-Repository)
- [makecatalogs](makecatalogs)
- [Manifests](Manifests)
- [Using Catalogs](Using-Catalogs)
- [Cimian With Git](Cimian-With-Git)
- [Command Line Tools](Command-Line-Tools)
