# Platform setup

The backend runs on .NET 10. HTTP sessions, decisions, provider adapters and
the agent loop can run without local execution tools.

| Host | Workspace files | Confined Bash and C# Code Mode | Explicit FullAccess Bash |
| --- | --- | --- | --- |
| Linux | bubblewrap | bubblewrap and util-linux | /bin/bash |
| macOS | sandbox-exec | sandbox-exec | /bin/bash |
| Windows | Windows file broker | AppContainer or explicitly configured WSL 2 | Git for Windows in Program Files |

Isolated operations fail if the required backend is unavailable. The harness
never switches an isolated operation to a host shell. Remove
`KELPIE_RUNNER=docker` and `KELPIE_CONTAINER_USER` from older configurations.
Linux and macOS select their sandbox automatically. Windows selects the file
broker and Windows Code Mode worker automatically.

## Linux

Install a bubblewrap release that supports `--size`, plus util-linux, GNU
coreutils and Bash. The host must allow
bubblewrap to create user namespaces. Code Mode uses prlimit for process
limits. Run `dotnet run -c Release --project Checks` to test the setup.

## macOS

The harness uses the system sandbox-exec utility with separate policies for
workspace tools and C# scripts. The script has access to the runtime and
worker directories and uses the tool broker for workspace operations. Apple
has deprecated sandbox-exec. Use a macOS installation that still provides it.
Run `dotnet run -c Release --project Checks -- --native` to test the setup.

## Windows

The file broker supports read, write, edit, ls, grep and find on local NTFS
paths. It rejects reparse points, alternate streams and multiply linked files.
Text reads are limited to 8 MiB. Search uses non-backtracking .NET regular
expressions.

Code Mode uses a fresh Windows AppContainer without network capabilities.
The worker uses an isolated runtime copy and receives workspace operations
only through the broker. A Job Object caps worker memory and process count
and ends the worker on cancellation. If the native isolation setup fails,
the call fails without launching an unrestricted worker.

### Shell discovery

The `shell` tool accepts `{command, timeout?}`. On Linux and macOS it runs
Bash. On Windows in workspace scope, the first writable tool catalog probes
PowerShell 7, Windows PowerShell and Bash inside AppContainer. If none works,
`shell` tries Command Prompt (`cmd.exe`) and stays unavailable if that probe
also fails. No probe failure grants host execution. Results are
cached for the host process. Restart after changing installations or settings.
The catalog describes the default shell and exposes working interpreters
individually through `powershell` and `bash`. Read-only turns hide and reject
all three tools. FullAccess keeps the existing host Git Bash policy for
`shell` and `bash`.

Set `KELPIE_BASH_PATH` to an absolute local path to `bash.exe` to pin a native Bash.
Otherwise discovery checks Git for Windows installations and the host PATH.
Use trusted shell installation directories. A successful probe checks basic
execution. External SDKs, installed modules and build tools may be absent.

Windows PowerShell 5.1 runs with module autoloading disabled because module
discovery can time out inside AppContainer. The tool description flags this
limited mode. Kelpie imports the management assembly explicitly. Use absolute
snapshot paths for commands such as `Get-Content` and `Set-Content` because the
PowerShell provider location can differ from the process working directory.

```powershell
$file = [IO.Path]::Combine([Environment]::CurrentDirectory, 'test')
Get-Content -LiteralPath $file
```

Other modules may be unavailable. PowerShell 7 takes priority.

Git Bash can fail during MSYS initialization inside AppContainer. In that
case the confined catalog omits that installation. Use the detected Windows
shell or explicitly configure WSL 2 for Linux Bash.

Workspace shells use a standard AppContainer without network capabilities.
Unlike the low-privilege Code Mode worker, they can read resources granted
to All Application Packages. Keep sensitive files private in Windows ACLs.

Each confined native shell runs on a disposable snapshot. The broker skips protected
names and reparse points, rejects hard-linked files and bounds the copy to
10,000 entries and 256 MiB. Changes disappear after the command. Use
`write` or `edit` for persistent updates. A job limits the process tree to
16 processes, 768 MiB per process and 1 GiB overall. Shell commands use
the same approval checks as Bash.

### Optional Linux environment

For Linux Bash and the WSL Code Mode worker, set `KELPIE_RUNNER=wsl` and set
`KELPIE_WSL_DISTRO` to the exact name of a trusted WSL 2 distribution.
Install a bubblewrap release that supports `--size`, plus GNU coreutils,
util-linux and Bash in that distribution.
Install the .NET 10 runtime in `/usr/share/dotnet`. Use standard `/mnt`
drive mappings, a non-root user and dedicated local workspace paths. Disable
WSL interop and keep secrets outside shared folders.

Confined Bash and Code Mode run inside separate bubblewrap namespaces.
The C# worker sees the .NET runtime and worker binaries and uses the broker
for files. FullAccess Bash requires explicit authorization and uses Git Bash.

Run `dotnet run -c Release --project Checks -- --wsl` on Windows with both WSL
variables set. This checks the standard WSL 2 kernel marker, the workspace
mount, absence of /mnt/c and /init, protected files and Code Mode. Custom
kernels without a WSL2 release marker will fail this diagnostic. On Linux,
`--wsl-policy` exercises the namespace policy only. The Windows workflow
runs native checks first, then provisions Ubuntu 24.04 under WSL 2 with
interop disabled and runs the integration checks as an unprivileged user.
The WSL Code Mode process disables ReadyToRun so the Linux runtime can
compile the Windows SDK compiler assemblies from their managed code.

## Portable checks and local inference

Run `dotnet run -c Release --project Checks -- --portable` for core and
integration fixtures that do not launch sandbox workers.

Managed local model installation targets Linux and Windows x64 and Arm64
and Apple silicon. On other targets use a compatible inference service
on loopback.
