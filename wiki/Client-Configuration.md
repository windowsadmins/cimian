# Client Configuration

Every Cimian client reads one configuration file. This page is the complete
reference for that file: where it lives, what format it uses, every key it
accepts, and what overrides it. If you have configured Munki, this is Cimian's
equivalent of `ManagedInstalls.plist`.

## Where the configuration lives

The client reads `%ProgramData%\ManagedInstalls\Config.yaml`. On a default
Windows installation that is `C:\ProgramData\ManagedInstalls\Config.yaml`, but
the path is resolved from the machine's `%ProgramData%` location rather than
hard-coded, so a relocated `ProgramData` moves the file with it.

You can point `managedsoftwareupdate` at a different file for a single run:

```
managedsoftwareupdate --config C:\Temp\test-config.yaml --checkonly --no-preflight
```

The alternate file applies only to that invocation. A normal run re-reads the
default file after the preflight step, which replaces the alternate one, so add
`--no-preflight` when you use `--config`. `--show-config`, `--cache-status`,
`--validate-cache` and `--clean-cache` always read the default file, whatever
`--config` says. Of the other tools, only `manifestutil` takes `--config`, and it
reads nothing from the file but `RepoPath`.

The client does not fall back to built-in defaults for this file. If it is
missing, a run goes on only when [policy or machine settings](#precedence-policy-and-machine-settings)
supply `SoftwareRepoURL`. If it cannot be read or parsed, or someone other than
SYSTEM or an administrator could have changed it, the run stops with an error. So
does a `RepoFormat` other than `yaml` or `plist`.

The installer and every run restrict `Config.yaml` to SYSTEM and administrators,
because it can hold repository credentials. `--show-config` and the repository
tools need an elevated prompt to read it.

## Format

The file is YAML. **Keys are PascalCase** — `SoftwareRepoURL`,
`ClientIdentifier`, `CacheRetentionDays`. Cimian does not accept snake_case or
camelCase spellings of these keys.

Unrecognised keys are discarded without a warning. That is the single most
common configuration mistake: a misspelled or wrongly-cased key produces no
error, no log line, and no effect. After any edit, confirm the result with
`managedsoftwareupdate --show-config`.

`SoftwareRepoURL` must be an `http://` or `https://` URL. For testing only, it can also be a
`file:///` URL naming a folder on the computer itself, such as `file:///C:/TestRepo`. The client
reads nothing outside that folder. It runs as SYSTEM and installs what the folder says to, so do
not use a folder that standard users can write to. UNC shares are not supported.

## Configuration keys

Defaults below are the values that apply when the key is absent from the file.

### Repository and identity

| Key | Type | Default | Effect |
|---|---|---|---|
| `SoftwareRepoURL` | string | none | Base URL of the served Cimian repository. Manifests are fetched from `<repo>/manifests/<name>.yaml`, catalogs from `<repo>/catalogs/<name>.yaml`, icons from `<repo>/icons/`, and packages from `<repo>/pkgs/<location>`. Required; must be `http` or `https`. |
| `RepoFormat` | string | `yaml` | Format of the repository's catalogs and manifests: `yaml` or `plist`. With `plist` the client requests `<repo>/catalogs/<name>` and `<repo>/manifests/<name>` with no extension, as Munki lays them out, and reads XML plists that use Cimian's keys. A file in the other format is refused. Any other value stops the run. |
| `ClientIdentifier` | string | none | Name of the primary manifest this device requests. When it is unset, resolution moves on to the machine's hostname. See [Client Identifier Resolution](Client-Identifier-Resolution) for the full fallback chain. |
| `Catalogs` | list of string | `["Production"]` | Catalogs to consult. An empty or absent list means `Production`. Precedence between catalogs is highest-version-wins, not list order. |
| `ManifestsPath` | string | `%ProgramData%\ManagedInstalls\manifests` | Local directory for downloaded manifests. An explicitly blank value resets to the default. |
| `CatalogsPath` | string | `%ProgramData%\ManagedInstalls\catalogs` | Local directory for downloaded catalogs. An explicitly blank value resets to the default. |

### Scheduling and run behaviour

Cimian has no configurable run interval. Cadence is set by the scheduled tasks,
not by this file — see [How Cimian Runs](How-Cimian-Runs).

| Key | Type | Default | Effect |
|---|---|---|---|
| `NoPreflight` | bool | `false` | Never run the preflight script. |
| `NoPostflight` | bool | `false` | Never run the postflight script. |
| `PreflightFailureAction` | string | `continue` | What to do when preflight exits non-zero. `abort` ends the session as failed and skips everything after it, including postflight. `warn` and any other value log a warning and continue. |
| `AutoRemove` | bool | `false` | Uninstall packages that Cimian installed but that no longer appear in any manifest. Only items that are uninstallable are removed. |
| `UsageStaleUninstallEnabled` | bool | `true` | Master switch for removing software that a pkgsinfo has marked for unused-software removal. |
| `UsageStaleUninstallMinimumHistoryDays` | int (days) | `14` | Minimum usage history the device must have before an item is removed for disuse, for any item whose pkgsinfo does not set its own `minimum_history_days`. An item's own value replaces this one. |
| `UsageStaleUninstallMaxSourceStalenessDays` | int (days) | `7` | If the usage telemetry on the device is older than this, the unused-software pass is skipped for the whole run. |

### Cache and retention

| Key | Type | Default | Effect |
|---|---|---|---|
| `CachePath` | string | `%ProgramData%\ManagedInstalls\Cache` | Root of the download cache. An explicitly blank value resets to the default, and so does an unsafe one (see below). |
| `CacheRetentionDays` | int (days) | `30` | Cached payloads whose last-write time is older than this are deleted at the start of each run, before downloading. `0` or a negative value disables pruning entirely. |

Inside `C:\ProgramData\ManagedInstalls` only `Cache\` and folders under it count as a
cache. A `CachePath` elsewhere is used only when the folder already exists, is not a
network path, a drive root, `%ProgramData%`, `%SystemRoot%`, `%ProgramFiles%` or the
profiles folder, and is protected and closed to everyone but SYSTEM and
Administrators. Anything else logs a warning and falls back to the default cache,
because SYSTEM installs whatever it downloads there.

Cimian keeps only one retention window for the cache. There is no per-package
retention and no size cap. See [The Download Cache](The-Download-Cache).

### Logging and reporting

| Key | Type | Default | Effect |
|---|---|---|---|
| `LogLevel` | string | `INFO` | Recorded and reported, but it does not gate output. Console and file verbosity come from the `-v` flags on the command line. |
| `Verbose` | bool | `false` | Same: written by the `-v` flags and reported by `--show-config`, but not read to decide what is logged. |
| `Debug` | bool | `false` | Same. |

Log retention is a hard-coded 30-day window over the whole log tree and is not
configurable from this file. See [Logging](Logging).

### Installer behaviour

| Key | Type | Default | Effect |
|---|---|---|---|
| `InstallerTimeout` | int (seconds) | `900` | Per-installer timeout. A pkgsinfo's own `installer_timeout` replaces it for that item. The file value is used as written; only the policy value has a 60-second floor. |
| `SbinInstallerPath` | string | none | Explicit path to the sbin installer executable. When unset, Cimian looks in `C:\Program Files\sbin\installer.exe` and then `C:\Program Files (x86)\sbin\installer.exe`. This key is not consulted by the self-update path, which always uses the first of those two literal paths. |
| `SbinInstallerTargetRoot` | string | `/` | Value passed to the sbin installer's `--target` argument. |
| `ForceChocolatey` | bool | `false` | Never use the sbin installer. A `.nupkg` goes straight to Chocolatey, and a `cimipkg`-built MSI goes to `msiexec`. |
| `PkgRequireSignature` | bool | `false` | Fail a `.pkg` install unless the package is signed with a private key by a signer in `PkgAllowedSigners`. The signature must verify, and the certificate must be a code signing certificate, in date, not revoked and chaining to a root the computer trusts. Unsigned packages and packages signed by an older `cimipkg` are refused. Other installer types are not checked. |
| `PkgAllowedSigners` | list of string | empty | Signers accepted for `.pkg` files: SHA-1 or SHA-256 certificate thumbprints, or full certificate subjects as Windows shows them. With `PkgRequireSignature` on and this empty, every `.pkg` is refused. A `.pkg` self-update is also refused when `Config.yaml` is missing, unless policy or machine settings supply these values. |

A `.nupkg` payload is installed with the sbin installer when it is present and
working, and with Chocolatey (`%ProgramData%\chocolatey\bin\choco.exe`) only if the
sbin installer is missing or fails. An item whose `installer.type` is `chocolatey`
always goes to Chocolatey. Chocolatey is never installed by the client; if
`choco.exe` is absent, those installs fail.

### Install-loop suppression

| Key | Type | Default | Effect |
|---|---|---|---|
| `LoopGuardEnabled` | bool | `true` | Master switch for install-loop suppression. When false, the client logs that suppression is off and installs a looping package on every run. |
| `LoopMaxTime` | int (days) | `7` | Upper bound on any single suppression window. |
| `LoopReprobeHours` | int (hours) | `24` | How long to wait before re-probing a package that has not converged. Capped at `LoopMaxTime`. |

Loop suppression is disabled outright during bootstrap runs, and on-demand and
recurring items are exempt from it. See
[Install Loop Prevention](Install-Loop-Prevention).

### Security and authentication

Cimian applies exactly one `Authorization` header, chosen by this precedence: a
DPAPI-protected Basic credential stored in the registry, then `AuthToken`, then
`AuthUser`/`AuthPassword`. Client certificates are independent and apply in
addition to whichever header is chosen.

| Key | Type | Default | Effect |
|---|---|---|---|
| `AuthToken` | string | none | Sent as `Authorization: Bearer <token>`. |
| `AuthUser` | string | none | Basic-auth user name. Stored in plain text in the file. |
| `AuthPassword` | string | none | Basic-auth password. Stored in plain text in the file. |
| `UseClientCertificate` | bool | `false` | Enable client-certificate (mTLS) authentication to the repository. |
| `ClientCertificatePath` | string | none | Path to a PFX/P12 file, or to a PEM certificate when used with `ClientKeyPath`. |
| `ClientCertificatePassword` | string | none | Password for the PFX/P12 file. |
| `ClientCertificateThumbprint` | string | none | Thumbprint to look up instead of a file. `LocalMachine\My` is searched first, then `CurrentUser\My`. |
| `ClientKeyPath` | string | none | Private key file to pair with a PEM `ClientCertificatePath`. |
| `SoftwareRepoCACertificate` | string | none | CA certificate used to validate the repository's TLS certificate. Chain validation is still performed against this root; it is not a blind-accept switch. |
| `UseClientCertificateCNAsClientIdentifier` | bool | `false` | Use the client certificate's common name as the primary manifest name, ahead of `ClientIdentifier`. |
| `AdditionalHttpHeaders` | list of string | none | Extra headers sent with every request, each written `Name: value`. See below. |
| `AdditionalHttpHeadersHttpsOnly` | bool | `false` | Send the repository credential and `AdditionalHttpHeaders` only on `https` requests; a plain `http` request goes without them. |
| `IgnoreSystemProxies` | bool | `false` | Connect straight to the repository, ignoring the proxy environment variables and the Windows proxy settings. |
| `ClientResourceURL` | string | `{SoftwareRepoURL}/client_resources` | Where the branding `client_resources` zip is downloaded from. See [Branding Managed Software Center](client-resources-sync). |
| `ClientResourcesFilename` | string | none | The zip to try first, ahead of the names built from the client's identity. `.zip` is added when it has no extension. |

The Basic credential in the registry is `HKLM\SOFTWARE\Cimian` value
`AuthHeader`, holding a Base64 blob protected with DPAPI at machine scope. It is
not settable from `Config.yaml` and not settable by MDM policy. See
[Securing The Repository](Securing-The-Repository).

`AdditionalHttpHeaders` takes a list, as Munki's setting of the same name does:

```yaml
AdditionalHttpHeaders:
  - "X-Client-Serial: ABC123"
  - "X-Client-Site: example"
```

Each entry is split at its first colon and trimmed. A later entry for the same
header replaces an earlier one. An entry with no colon, with a character outside
printable ASCII, or naming `Authorization` or `User-Agent` is skipped with a
warning that gives its position but not its value. The headers go on every
request, including to a payload host named by an absolute `installer.location`.
`--show-config` prints the header names with their values masked.

Cimian does not implement Windows Integrated authentication (NTLM, Negotiate or
Kerberos) or shared-access-signature tokens.

#### Proxy

Every request uses .NET's default proxy, unless `IgnoreSystemProxies: true` is set, which
connects straight to the repository and ignores both of these:

1. The environment variables `HTTPS_PROXY`, `HTTP_PROXY` and `ALL_PROXY`, with the hosts
   that need no proxy in `NO_PROXY`, separated by commas.
2. Without those, the Windows proxy settings of the account the client runs as.

Scheduled runs use the SYSTEM account, so a proxy that a user sets in Windows Settings does
not apply to them. Set the variables for the whole computer instead, then restart it so that
services see them:

```
[Environment]::SetEnvironmentVariable('HTTPS_PROXY', 'http://proxy.example.com:3128', 'Machine')
[Environment]::SetEnvironmentVariable('NO_PROXY', 'cache.example.com', 'Machine')
```

Other software on the computer reads the same variables.

### Repository authoring keys

The admin tools read the same `Config.yaml` on the machine where you author the
repository. The client ignores these keys, and these tools ignore the client's.
`cimiimport --config` sets them interactively and `cimiimport --config-auto`
writes defaults; both leave every other key in the file as it was.

| Key | Type | Default | Effect |
|---|---|---|---|
| `RepoPath` | string | none; `cimiimport` falls back to the git checkout it runs in | Local path of the repository working copy. Read by `cimiimport`, `makepkginfo`, `makecatalogs` and `manifestutil`. |
| `DefaultCatalog` | string | `Development` | Catalog `cimiimport` offers for a new item when nothing else names one. |
| `DefaultArch` | string | `x64,arm64` | Architecture `cimiimport` records when the installer does not reveal one. |
| `OpenImportedYaml` | bool | `true` | Open the new pkgsinfo in an editor after an interactive import. |
| `CloudProvider` | string | `none` | Written by `cimiimport --config` (`aws`, `azure` or `none`). Nothing reads it. |
| `CloudBucket` | string | empty | Written by `cimiimport --config`. Nothing reads it. |

## Precedence: policy and machine settings

Every key in this page that `managedsoftwareupdate` reads can also be set in the registry,
in two places. The order is, highest first:

1. A command-line flag, for that run only
2. Policy: `HKLM\SOFTWARE\Policies\Cimian`, written by an MDM or Group Policy
3. Machine settings: `HKLM\SOFTWARE\Cimian\Settings`, set per computer by an administrator
4. `Config.yaml`
5. Built-in defaults

Value names are the `Config.yaml` key names. Both keys are read in the 64-bit view, on every
configuration load. Environment variables are not a source.

| Setting type | Registry type |
|---|---|
| Text | `REG_SZ` or `REG_EXPAND_SZ` |
| True or false | `REG_DWORD` 0 or 1, or `REG_SZ` holding `true`, `false`, `yes`, `no`, `1` or `0` |
| Number | `REG_DWORD`, `REG_QWORD`, or `REG_SZ` holding an integer |
| List | `REG_MULTI_SZ`, or `REG_SZ` with one entry per line |

A blank text value or an empty list counts as not set. A value that cannot be read as its type
is ignored with a warning, and the next source applies. So is an `InstallerTimeout` below 60
and any negative number. A `CachePath` from the registry has to pass the same safety check as
one from the file.

When `Config.yaml` is missing, a run goes on only if policy or machine settings supply
`SoftwareRepoURL`. When the file exists but is refused or cannot be parsed, the run stops.

`managedsoftwareupdate --show-config` lists the keys the registry set and which layer set them.

The keys only the repository tools read, such as `RepoPath` and `DefaultCatalog`, come from
`Config.yaml` alone.

Managed Software Center and CimianStatus read further values from the same key, for
branding, the Help link and category icons; see
[Configuring Clients With Intune](Configuring-Clients-With-Intune).

Cimian does not read `HKLM\SOFTWARE\Cimian\Config`. That key appears in older
documentation and has never been consulted by the client.

For delivering these values from an MDM, see
[Configuring Clients With Intune](Configuring-Clients-With-Intune).

## A minimal working configuration

Two keys are enough for a working client. Catalogs default to `Production` and
the manifest name defaults to the machine name.

```yaml
SoftwareRepoURL: https://cimian.example.com/repo
ClientIdentifier: WORKSTATION-01
```

## A commented walkthrough

The following file is a fuller example. Each key is explained below it rather
than inside it, so the block can be pasted as-is.

```yaml
SoftwareRepoURL: https://cimian.example.com/repo
ClientIdentifier: lab-standard
Catalogs:
  - Testing
  - Production
CacheRetentionDays: 14
InstallerTimeout: 3600
PreflightFailureAction: abort
AutoRemove: true
LoopReprobeHours: 12
AuthUser: cimian-client
AuthPassword: change-me
```

`SoftwareRepoURL` names the served repository. Every manifest, catalog, icon and
package URL is built from it.

`ClientIdentifier` requests `https://cimian.example.com/repo/manifests/lab-standard.yaml`
as the primary manifest. Setting it here means every device with this file shares
one manifest regardless of machine name.

`Catalogs` lists two catalogs. Both are downloaded and merged, and when an item
exists in both the higher version wins — listing `Testing` first does not make it
authoritative, its newer version does.

`CacheRetentionDays: 14` prunes cached payloads more aggressively than the
30-day default. Set this low on machines with small system drives; superseded
multi-gigabyte payloads are the usual cause of a full disk.

`InstallerTimeout: 3600` allows an hour per installer instead of fifteen minutes.
Raise this before deploying large suites; the run kills an installer that exceeds
it.

`PreflightFailureAction: abort` turns the preflight script into a gate. If it
exits non-zero, the session ends immediately as failed and nothing is installed.
The default, `continue`, only logs a warning.

`AutoRemove: true` uninstalls Cimian-installed software that has dropped out of
every manifest. Removal from a manifest becomes a removal from the device, so
enable this only when your manifests are the intended complete picture.

`LoopReprobeHours: 12` halves the wait before a suppressed package is retried.

`AuthUser` and `AuthPassword` are stored in clear text. Prefer the
DPAPI-protected registry credential or a client certificate on any device you do
not fully control.

## Keys that exist but do nothing

These keys deserialise without error, but nothing in the client acts on them.

| Key | Reality |
|---|---|
| `CheckOnly` | Check-only mode comes only from the `--checkonly` flag. Setting this in the file does not make runs check-only. |
| `LocalOnlyManifest` | Only the `--local-only-manifest` flag selects a local manifest. The file value is displayed and otherwise ignored. |
| `PreferSbinInstaller` | Not consulted anywhere. The sbin installer is always tried first for a `.nupkg`; `ForceChocolatey` is the only switch. |
| `LogLevel`, `Verbose`, `Debug` | Written by the `-v` flags and reported, but not read to gate any output. |

## Verifying what a client is using

`--show-config` prints the effective values after the file has been read and
machine settings and policy applied:

```
managedsoftwareupdate --show-config
```

It does not print `CacheRetentionDays`. To confirm that value, along with the
cache path, size and oldest entry:

```
managedsoftwareupdate --cache-status
```

## See also

- [How Cimian Runs](How-Cimian-Runs)
- [Client Identifier Resolution](Client-Identifier-Resolution)
- [Configuring Clients With Intune](Configuring-Clients-With-Intune)
- [Securing The Repository](Securing-The-Repository)
- [The Download Cache](The-Download-Cache)
- [Install Loop Prevention](Install-Loop-Prevention)
- [Logging](Logging)
- [managedsoftwareupdate](managedsoftwareupdate)
