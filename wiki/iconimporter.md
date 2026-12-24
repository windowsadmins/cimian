# iconimporter

`iconimporter` takes application icons out of the installers in a repository and saves them
as PNG files in its `icons/` folder, where the client looks for them. It is the counterpart
of Munki's tool of the same name.

## Use

Run it for every item in a repository:

```
iconimporter D:\repo
```

Run it for chosen items, replacing icons that already exist:

```
iconimporter D:\repo --item ExampleApp --item ExampleUtility --force
```

| Option | Meaning |
|---|---|
| `repo-path`, or `--repo_path`, `-r` | The repository. Without it, `RepoPath` from Config.yaml is used. |
| `--item`, `-i` | A pkgsinfo `name` to process. Repeat for more. |
| `--force`, `-f` | Write the icon even when one is already there. |
| `-V` | Print the version. |

It exits 1 when an installer could not be read or is missing, or a named item does not
exist. An installer with no icon is not a failure.

## What it writes

For the newest version of each item it reads the installer under `pkgs/` and writes
`icons/<icon_name>`, or `icons/<name>.png` when the pkgsinfo sets no `icon_name`. No pkgsinfo
or catalog is changed, so `makecatalogs` need not be run. Devices fetch the icon on their
next check; see [Product Icons And Screenshots](Product-Icons-And-Screenshots).

Icons larger than 256 pixels are scaled down. Smaller ones keep their size.

## Where the icon comes from

| Installer | Looked at, in order |
|---|---|
| `.exe` | The program's own icon |
| `.msi` | The Add/Remove Programs icon, the rest of the `Icon` table, then the largest programs in the embedded cabinets |
| `.nupkg`, `.pkg` | The `<icon>` the nuspec declares, `icon.png` or `icon.ico`, then the largest programs in the payload |
| `.msix`, `.appx`, bundles | The logos named in the manifest, at their largest variant |

Other types, such as `.ps1`, are skipped, as is an installer given as an `http` address.

A setup program often carries the icon of the tool that built it rather than the
application's. Check the results, and copy a better image over any that is wrong; it is kept
on later runs.

## Safety

Installers are only read. None is run or installed. Archive entries are read into memory with
a size limit. Only an MSI's cabinets, and the programs expanded from them, are written to a
private temporary folder, which is removed afterwards. Both have size limits, and expanding
has a time limit.

## See also

- [Product Icons And Screenshots](Product-Icons-And-Screenshots)
- [cimiimport](cimiimport)
