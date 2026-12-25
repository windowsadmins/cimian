# manifestutil

`manifestutil` creates, shows, searches, copies, renames and deletes manifests in the
repo, and edits their item lists, catalogs and included manifests. It can also file
self-service requests on the client it runs on. It is a flag-driven tool; conditional
items you edit in the manifest YAML directly. This page covers every option.

## Synopsis

```
manifestutil [-l|--list-manifests] [-n|--new-manifest <name>]
             [-m|--manifest <name>] [-a|--add-pkg <package>]
             [-r|--remove-pkg <package>] [-s|--section <section>]
             [--selfservice-request <package>] [--selfservice-remove <package>]
             [-d|--display-manifest <name> [--expand-includes]] [--find <text>]
             [--list-catalogs] [--list-catalog-items <catalog>]
             [--copy-manifest <name> --new-name <name>]
             [--rename-manifest <name> --new-name <name>] [--delete-manifest <name>]
             [--add-catalog <catalog>] [--remove-catalog <catalog>]
             [--add-included-manifest <name>] [--remove-included-manifest <name>]
             [--move-install-to-uninstall <package>]
             [-c|--config <path>] [-V]
```

`manifestutil` has no subcommands and no interactive mode. Every invocation is a
single non-interactive action, safe to script; it never prompts and never opens
an editor. Run it with no options and it prints a short hint and exits 0, provided it
can read a repo path (see below); without one it exits 1.

## Options

| Option | Short | Argument | Default | Effect |
|---|---|---|---|---|
| `--list-manifests` | `-l` | — | — | List the manifest files in the repo. |
| `--new-manifest` | `-n` | name | — | Create an empty manifest with that name. |
| `--manifest` | `-m` | name | — | The manifest to operate on, without the `.yaml` extension. |
| `--add-pkg` | `-a` | package | — | Add an item to `--manifest`. |
| `--remove-pkg` | `-r` | package | — | Remove an item from `--manifest`. |
| `--section` | `-s` | section | `managed_installs` | Which section `--add-pkg` and `--remove-pkg` act on. |
| `--selfservice-request` | — | package | — | Request a package through self-service on this computer. |
| `--selfservice-remove` | — | package | — | Withdraw a self-service request on this computer. |
| `--config` | `-c` | path | `%ProgramData%\ManagedInstalls\Config.yaml` | Configuration file to read `RepoPath` from. |
| `-V` | — | — | — | Print `manifestutil version <n>` and exit. |
| `--version` | — | — | — | Print the build version and exit. |
| `--help` | — | — | — | Print usage and exit. |

`--section` accepts exactly `managed_installs`, `managed_uninstalls`,
`managed_updates`, `optional_installs`, `default_installs` and `featured_items`.
Matching is case-insensitive; anything else is an error and exits 1. Catalogs and
included manifests have their own options, below.

## Reading the repo

| Option | Effect |
|---|---|
| `--display-manifest <name>` | Print the manifest file. |
| `--display-manifest <name> --expand-includes` | Print it with each included manifest's contents in place. A manifest already shown is left as its name. |
| `--find <text>` | Search every manifest, subfolders and conditional items included, and print `manifest: key: value` for each match. Case-insensitive. |
| `--list-catalogs` | List the catalogs in the repo. |
| `--list-catalog-items <catalog>` | List the item names in one catalog. |

```
manifestutil --display-manifest WORKSTATION-01 --expand-includes
```

```
manifestutil --find ExampleApp
```

## Copying, renaming and deleting

```
manifestutil --copy-manifest WORKSTATION-01 --new-name WORKSTATION-02
```

```
manifestutil --rename-manifest WORKSTATION-02 --new-name labs/WORKSTATION-02
```

```
manifestutil --delete-manifest labs/WORKSTATION-02
```

An existing manifest is never overwritten. A `name:` line that matched the old file name
is updated. Renaming and deleting warn about each manifest that still includes the old
name; those are not edited for you.

## Catalogs, included manifests and moving an item

Each of these needs `--manifest`:

```
manifestutil --manifest WORKSTATION-01 --add-catalog Production
```

```
manifestutil --manifest WORKSTATION-01 --add-included-manifest site-default
```

```
manifestutil --manifest WORKSTATION-01 --move-install-to-uninstall ExampleApp
```

`--remove-catalog` and `--remove-included-manifest` reverse the first two. An included
manifest must exist. `--move-install-to-uninstall` exits 1 if the item is not in
`managed_installs`.

These commands, and those in the two sections above, run one at a time and cannot be
combined with other actions.

## How it finds the repo

`manifestutil` reads the `RepoPath` key from a configuration file, the key
`cimiimport --config` writes, and works in `<RepoPath>\manifests`. The older lower-case
`repo_path` is still read. The file defaults to
`%ProgramData%\ManagedInstalls\Config.yaml` and can be overridden per invocation
with `--config`.

That means the tool normally runs on a machine whose Cimian configuration already
points at the repo. To run it elsewhere — an admin workstation with a mounted
repo, for instance — write a small YAML file containing just the repo path and
pass it with `--config`:

```yaml
RepoPath: C:\CimianRepo
```

```
manifestutil --config C:\CimianRepo\adminconfig.yaml --list-manifests
```

If the configuration file does not exist, the run fails with
`Error: Config file not found: <path>` and exit 1. If it exists but sets no
`RepoPath`, it fails with `Error: RepoPath not configured in Config.yaml`.

The two `--selfservice-*` options are the exception: they are handled before the
configuration is read, so they work on a machine with no `RepoPath` at all.

## Listing manifests

```
manifestutil --list-manifests
```

This prints `Available manifests:` followed by the file names, with the `.yaml`
extension, sorted. Only `<RepoPath>\manifests` itself is listed — manifests
filed into subdirectories do not appear.

If the directory does not exist you get `Error: Manifest directory not found:
<path>` and exit 1.

## Creating a manifest

```
manifestutil --new-manifest WORKSTATION-01
```

This writes `<RepoPath>\manifests\WORKSTATION-01.yaml` and prints
`New manifest created: <path>`. The new file contains only its name:

```yaml
name: WORKSTATION-01
```

If a manifest with that name already exists the run fails with
`Error: Manifest 'WORKSTATION-01' already exists` and exit 1 — an existing
manifest is never overwritten. The name is used verbatim as the file name, so it
must be valid as one.

## Adding a managed install

`--add-pkg` needs `--manifest`; on its own it does nothing. The default section is
`managed_installs`, so this adds `ExampleApp` to that list:

```
manifestutil --manifest WORKSTATION-01 --add-pkg ExampleApp
```

The tool prints `Added ExampleApp to managed_installs in WORKSTATION-01` and the
file becomes:

```yaml
name: WORKSTATION-01
managed_installs:
- ExampleApp
```

Adding an item that is already in that section is a no-op — the comparison is
case-insensitive, and the file is rewritten unchanged. If the repo has catalogs and none
holds the item, `manifestutil` adds it anyway and warns, so run `makecatalogs` after
importing and before editing manifests.

The same form with `--section` targets the other lists:

```
manifestutil --manifest WORKSTATION-01 --add-pkg LegacyApp --section managed_uninstalls
```

```
manifestutil --manifest WORKSTATION-01 --add-pkg ExampleApp --section managed_updates
```

## Adding an optional install

Optional installs are the items a user can choose in Managed Software Center:

```
manifestutil --manifest WORKSTATION-01 --add-pkg ExampleApp --section optional_installs
```

Short form:

```
manifestutil -m WORKSTATION-01 -a ExampleApp -s optional_installs
```

## Removing an item

```
manifestutil --manifest WORKSTATION-01 --remove-pkg ExampleApp --section optional_installs
```

If the item was there it is removed, the file is saved, and the tool prints
`Removed ExampleApp from optional_installs in WORKSTATION-01`. If it was not, the
tool prints `Package ExampleApp was not in optional_installs in WORKSTATION-01`
and still **exits 0** — a removal that changed nothing is not an error, which
matters if you are checking exit codes in a script.

Removing an item from `managed_installs` stops Cimian keeping it up to date; it
does not uninstall it. To uninstall, add the item to `managed_uninstalls` — see
[Uninstalling Software](Uninstalling-Software).

If the target manifest file does not exist, both `--add-pkg` and `--remove-pkg`
fail with `Error: Manifest file not found: <path>` and exit 1.

## What saving keeps

Included manifest names are written without the `.yaml` extension, and any
backslashes in them are normalised to forward slashes when the file is saved. When
`manifestutil` saves a manifest it keeps `conditional_items` and any key it does not
know, in the order they were in. Comments are lost. See [Manifests](Manifests) for
what the keys mean and how inclusion resolves.

## Listing what a manifest resolves to

`--expand-includes` shows the manifest tree, but does not evaluate conditions or look
items up in catalogs. To see the resolved set for a client, run a check-only session on
that client and read the result:

```
managedsoftwareupdate --checkonly
```

That walks the client's manifest and everything it includes, resolves items
against the catalogs, and writes the outcome to
`%ProgramData%\ManagedInstalls\InstallInfo.yaml`. To resolve a specific manifest
rather than the one the client identifier selects:

```
managedsoftwareupdate --checkonly --manifest WORKSTATION-01
```

See [managedsoftwareupdate](managedsoftwareupdate) and
[Client Identifier Resolution](Client-Identifier-Resolution).

## Self-service requests

`--selfservice-request` and `--selfservice-remove` do not touch the repo. They file a request
on the machine you run them on, the same way Managed Software Center does: a small file in
`%ProgramData%\ManagedInstalls\selfservice\`, which users can add to without elevation. On its
next run `managedsoftwareupdate` merges the request into
`%ProgramData%\ManagedInstalls\SelfServeManifest.yaml` and deletes the file.

```
manifestutil --selfservice-request ExampleApp
```

The tool prints `Requested 'ExampleApp'` and
`Package will be processed on next 'managedsoftwareupdate' run.`

```
manifestutil --selfservice-remove ExampleApp
```

This withdraws the request: the package is taken out of the `managed_installs`,
`managed_uninstalls` and `optional_installs` lists of the self-service manifest. The tool prints
`Withdrew the request for 'ExampleApp'`, and the change takes effect on the next run.

A package name that is empty, longer than 256 characters or contains control characters is
rejected with exit 1. Requesting a package here does not make it installable: it has to be
offered to that client as an optional install by a manifest, and a request for anything else
is dropped. See [Optional Installs And Self Service](Optional-Installs-And-Self-Service).

## Order of evaluation

When several options are given, `manifestutil` acts on the first one that
applies and ignores the rest:

1. `-V`
2. `--selfservice-request`
3. `--selfservice-remove`
4. `--list-manifests`
5. `--new-manifest`
6. `--manifest` with `--add-pkg`
7. `--manifest` with `--remove-pkg`

So `--new-manifest X --add-pkg Y` creates the manifest and does **not** add the
package. Use two invocations:

```
manifestutil --new-manifest WORKSTATION-01
```

```
manifestutil --manifest WORKSTATION-01 --add-pkg ExampleApp
```

## Exit codes

| Code | Meaning |
|---|---|
| 0 | The action succeeded, including "already present" and "was not there". |
| 1 | The configuration file is missing, or sets no `RepoPath`. |
| 1 | `--section` is not one of the valid names. |
| 1 | `<RepoPath>\manifests` does not exist. |
| 1 | `--new-manifest` names a manifest that already exists. |
| 1 | The manifest named by `--manifest` does not exist. |
| 1 | A self-service package name is invalid. |

## Limitations

- No interactive mode. Every action is one command.
- `conditional_items`, `managed_profiles`, `managed_apps` and any other key not
  covered above must be hand-edited.
- Saving a manifest loses its comments.
- An item missing from every catalog is warned about, not refused.
- `--list-manifests` does not recurse into subdirectories of `manifests\`.
- There is no command to evaluate a manifest into its resolved item set.
- Nothing is written to the repo's version control; commit the changed manifest
  yourself. See [Cimian With Git](Cimian-With-Git).

## See also

- [Manifests](Manifests)
- [Conditional Items](Conditional-Items)
- [Optional Installs And Self Service](Optional-Installs-And-Self-Service)
- [Client Identifier Resolution](Client-Identifier-Resolution)
- [The Cimian Repository](The-Cimian-Repository)
- [managedsoftwareupdate](managedsoftwareupdate)
- [Command Line Tools](Command-Line-Tools)
