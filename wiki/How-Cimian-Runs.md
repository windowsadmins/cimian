# How Cimian Runs

Cimian is not a daemon that decides for itself when to work. A scheduled task
runs the client hourly, a Windows service watches for trigger files so that
something else can ask for a run right now, and you can invoke the client
directly. This page covers all three, the run modes they produce, and how to
change the cadence.

## Scheduled tasks

Installing Cimian registers two scheduled tasks: the hourly run below, and
`Cimian Watchdog`, which checks the installation every four hours. Both run as
`SYSTEM` with the highest privileges.

### Cimian Managed Software Update Hourly

This is the task that actually deploys software.

- Action: `managedsoftwareupdate.exe --auto`, with the Cimian install directory
  as the working directory.
- Trigger: a single trigger five minutes after installation, repeating every hour
  indefinitely.
- Execution time limit: 4 hours. A first run on a freshly imaged machine installs
  the whole manifest, and large packages carry download timeouts of their own, so
  the limit is generous by design.
- Restart on failure: up to 3 times, 10 minutes apart.
- Runs only when a network is available, starts as soon as possible if a
  scheduled start was missed, wakes the machine to run, starts on battery and is
  not stopped when the machine switches to battery.

Hourly triggers cannot stack. The task's multiple-instances policy is the Windows
default, which ignores a new start while the previous one is still running, so a
three-hour first run is not joined by two more.

### Checking the installation

`managedsoftwareupdate --self-check` confirms that `managedsoftwareupdate.exe`,
`cimitrigger.exe` and `cimiwatcher.exe` are present in the Cimian install
directory and writes `%ProgramData%\ManagedInstalls\cimian_selfcheck.json`
describing what it found. It exits `0` when healthy, `2` when a binary is missing,
and `3` when it could not write the marker or hit an unexpected error. It reports
only; it installs and repairs no program files. The `Cimian Watchdog` task runs
it every four hours.

## The watcher service and trigger files

`CimianWatcher` is a Windows service, display name `Cimian Watcher Service`,
started automatically and configured to restart three times at one-minute
intervals if it fails. It exists so that something other than the clock can ask
for a run.

The service polls every 10 seconds — it does not use file-system change
notifications — for two flag files in `%ProgramData%\ManagedInstalls`, and for
request files with the same names plus a unique suffix in its `triggers\` folder:

| Flag file | Meaning | Arguments used |
|---|---|---|
| `.cimian.bootstrap` | Run with the status window visible | `--auto --show-status -vv` |
| `.cimian.headless` | Run with no window | `--auto --show-status` |

The flag files at the root are honoured only when SYSTEM or an administrator owns
them. A standard user's tools write to `triggers\` instead, one file per request.
The service holds all run requests until it has secured the permissions on
`ManagedInstalls`.

A root flag fires when the file is new, or when its last-write time has advanced since
the service last looked. The service deletes the flag file **before** launching
the client; deletion is the acknowledgement signal that Managed Software Center
and `cimitrigger` wait for.

If a flag file contains a line beginning `Args:`, the rest of that line replaces
the default arguments, and the status window is not launched automatically — the
caller is assumed to be managing its own interface. Only a fixed set of arguments
is accepted; a request with any other argument is deleted and nothing runs. See
[cimiwatcher](cimiwatcher#the-args-line).

Runs are serialised. While one triggered run is in flight, a newly written flag
file is left on disk untouched and consumed on the first poll after the run
exits. This matters because `managedsoftwareupdate` holds a global single-instance
mutex: a second concurrent launch would simply print
`Another instance of managedsoftwareupdate is running. Exiting.` and return 1.

The service is also what applies a staged self-update. It checks for one at
service start, on every 10-second poll when the machine is idle, and immediately
after any flag-triggered run finishes. See [Updating Cimian](Updating-Cimian).

`.cimian.bootstrap` at the root does double duty: it is both the GUI trigger file and the
persistent bootstrap-mode flag. The service leaves a flag written by
`--set-bootstrap-mode` in place, so that run is a bootstrap run; any other flag is
deleted before the client starts.

## On-demand runs

`cimitrigger` is the supported way to ask for a run without writing files by
hand. It writes a request file into `triggers\`, then polls every 500 ms for up to 15
seconds for the service to delete it. If the service never acknowledges,
`cimitrigger` removes its own request file and falls back to running the client
directly with elevation.

```
cimitrigger gui
```

```
cimitrigger headless
```

To skip the service attempt entirely and elevate directly:

```
cimitrigger --force gui
```

`--force` is a subcommand whose name happens to start with two dashes, and it
takes its mode as a positional argument — `gui` or `headless`. Any other value is
an error.

Managed Software Center triggers runs the same way when a user asks to install or
remove something, passing an `Args:` line so that only the requested items are
processed.

Writing the flag file yourself works from an elevated prompt or as SYSTEM, and is
the pattern used by remediation scripts run from an MDM:

```powershell
New-Item -Path 'C:\ProgramData\ManagedInstalls\.cimian.headless' -ItemType File -Force
```

There is no named pipe, HTTP listener or WMI provider for triggering a run. The
`--show-status` flag makes the client connect to a loopback TCP port that the status
window or Managed Software Center listens on, and that carries progress and a stop
command, not a request to run.

## Run modes

Every session records one run type, derived from the flags it was given:

| Run type | Entered by | Behaviour |
|---|---|---|
| `bootstrap` | `--bootstrap`, or the presence of `.cimian.bootstrap` at the moment the client starts | Loop suppression is disabled entirely; restart and logout actions are performed rather than merely recommended. Self-clears the bootstrap flag only if every install and uninstall in the session succeeded. |
| `auto` | `--auto` | The hourly task's mode. Restarts and logouts are performed. While a user is active (any connected, unlocked session, console or remote desktop, with input in the last 5 minutes, or one that cannot be judged), items that are not marked unattended, or whose `restart_action` would interrupt the user, are deferred. |
| `checkonly` | `--checkonly` | Reports what would happen, writes `InstallInfo.yaml`, installs nothing. Postflight runs, as after any other run. |
| `installonly` | `--installonly` | Recorded as the run type only. The flag does not change what the run does: status is checked and items are installed exactly as in a `manual` run. |
| `manual` | none of the above | A plain interactive run. |

Bootstrap mode has no convergence loop. Each invocation is one session; the
repetition that eventually converges a fresh machine comes from the hourly task.
See [Bootstrapping With Cimian](Bootstrapping-With-Cimian).

`managedsoftwareupdate` requires administrative rights. A non-elevated run aborts
with exit code 1.

## What a run does

In order:

1. Start a session, and mark any previous session whose process is no longer
   alive as aborted.
2. Drain package-script output stranded by a previous interrupted run.
3. Check for administrative rights; abort if absent.
4. Create the working directories and normalise their casing.
5. Empty the local `manifests` directory, and remove anything in `catalogs` that is not a
   cached catalog only administrators can change.
6. Run the preflight script, then reload configuration and rebuild the repository
   clients, because preflight may have rewritten `SoftwareRepoURL` or
   `ClientIdentifier`. See [Preflight and Postflight Scripts](Preflight-And-Postflight-Scripts).
7. Fetch the primary manifest and everything it includes, evaluate conditional
   items, merge the self-service manifest, and deduplicate items.
8. Load the catalogs.
9. Validate and clean the download cache, and prune entries past their retention
   age.
10. Check the status of every item and bucket it into install, update, uninstall
    or loop-suppressed. See [How Cimian Decides What Needs To Be Installed](How-Cimian-Decides-What-Needs-To-Be-Installed).
11. Apply auto-removal and unused-software removal, if enabled.
12. Apply the `--item` filter, if given.
13. Resolve dependencies.
14. Sync icons from the repo for Managed Software Center. A `--checkonly` run
    stops here: it prints its tables, writes the reports and `InstallInfo.yaml`,
    and exits 0.
15. Defer items blocked by an install window, by a running blocking application,
    or by an active user in `--auto` mode. See
    [Blocking Applications](Blocking-Applications) and
    [Force Installs and Deadlines](Force-Installs-And-Deadlines).
16. Download optional items marked `precache`.
17. Download and install, splitting any Cimian self-update out to be staged
    rather than installed inline.
18. Uninstall, with what requires or updates each item going first, and remove satisfied removal requests from the self-service
    manifest.
19. Write the reports and `InstallInfo.yaml`, run the postflight script, then end
    the session.
20. In `auto` and `bootstrap` runs, perform a restart or logout if a processed item
    requires one. A restart is scheduled five minutes out; for a logout, active users
    are warned and signed out after five minutes. Restart takes precedence over logout. Any other run only recommends
    it; when Managed Software Center started the run, it offers **Restart Now** or **Log
    Out Now** in a [notification](Managed-Software-Center#notifications).

A session that crashes with an unhandled exception ends without running
postflight.

## How do I make it run right now

The quickest way, from an elevated console on the machine:

```
managedsoftwareupdate --auto -vv
```

To see the status window as a user would:

```
cimitrigger gui
```

To force a run with no window from a remote management tool running as SYSTEM, write
the headless flag file and let the service pick it up within 10 seconds:

```powershell
New-Item -Path 'C:\ProgramData\ManagedInstalls\.cimian.headless' -ItemType File -Force
```

To see what would happen without changing anything:

```
managedsoftwareupdate --checkonly -vv
```

To act on one item only:

```
managedsoftwareupdate --auto --item ExampleApp
```

`--item` must be a single flag with multiple values — `--item AppOne AppTwo`.
Repeating the flag is an error.

To run the hourly task on demand rather than the executable directly:

```powershell
Start-ScheduledTask -TaskName 'Cimian Managed Software Update Hourly'
```

If a run appears to do nothing and exits immediately, check whether another
instance already holds the single-instance mutex; the client says so on standard
error and returns 1.

## Changing the schedule

The cadence is not configurable from `Config.yaml`. There is no interval key.
Changing it means changing the scheduled task.

To move the managed run to every four hours:

```powershell
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Hours 4)
Set-ScheduledTask -TaskName 'Cimian Managed Software Update Hourly' -Trigger $trigger
```

To stop automatic runs without uninstalling Cimian:

```powershell
Disable-ScheduledTask -TaskName 'Cimian Managed Software Update Hourly'
```

Both changes are undone by the next Cimian installation or upgrade, which
re-registers the hourly task with its built-in schedule. If you need a non-default cadence to survive upgrades,
re-apply it from your management system after each Cimian deployment.

Disabling or stopping the `CimianWatcher` service stops on-demand triggering and
stops staged self-updates from being applied, but does not affect the hourly
task.

## See also

- [Client Configuration](Client-Configuration)
- [Client Identifier Resolution](Client-Identifier-Resolution)
- [Configuring Clients With Intune](Configuring-Clients-With-Intune)
- [Bootstrapping With Cimian](Bootstrapping-With-Cimian)
- [Updating Cimian](Updating-Cimian)
- [managedsoftwareupdate](managedsoftwareupdate)
- [cimitrigger](cimitrigger)
- [cimiwatcher](cimiwatcher)
- [Preflight and Postflight Scripts](Preflight-And-Postflight-Scripts)
- [Logging](Logging)
