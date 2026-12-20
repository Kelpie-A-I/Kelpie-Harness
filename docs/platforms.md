# Platform setup

The backend runs on .NET 10. HTTP sessions, decisions, provider adapters and
the agent loop can run without local execution tools.

| Host | Workspace files | Confined Bash and C# Code Mode | Explicit FullAccess Bash |
| --- | --- | --- | --- |
| Linux | bubblewrap | bubblewrap and util-linux | /bin/bash |
| macOS | sandbox-exec | sandbox-exec | /bin/bash |
| Windows | Windows file broker | WSL 2 for Bash, AppContainer for Code Mode | Git for Windows in Program Files |

Isolated operations fail if the required backend is unavailable. The harness
never switches an isolated operation to a host shell. Remove
`KELPIE_RUNNER=docker` and `KELPIE_CONTAINER_USER` from older configurations.
Linux and macOS select their sandbox automatically. Windows selects the file
broker and Windows Code Mode worker automatically. Confined Bash requires an
explicit WSL distribution.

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

For confined Bash, or to opt into the WSL Code Mode worker, set `KELPIE_RUNNER=wsl` and set
`KELPIE_WSL_DISTRO` to the exact name of a trusted WSL 2 distribution.
Install a bubblewrap release that supports `--size`, plus GNU coreutils,
util-linux and Bash in that distribution.
Install the .NET 10 runtime in `/usr/share/dotnet`. Use standard `/mnt`
drive mappings, a non-root user and dedicated local workspace paths. Disable
WSL interop and keep secrets outside shared folders.

Confined Bash and Code Mode run inside separate bubblewrap namespaces.
The C# worker sees the .NET runtime and worker binaries and uses the broker
for files. FullAccess Bash requires explicit authorization and uses Git Bash.

Run `dotnet run -c Release --project Checks -- --native` with both WSL
variables set to verify the actual distribution. The Windows workflow
covers the file broker, native Code Mode and WSL argument construction. It does not start WSL.

## Portable checks and local inference

Run `dotnet run -c Release --project Checks -- --portable` for core and
integration fixtures that do not launch sandbox workers.

Managed local model installation targets Linux and Windows x64 and Arm64
and Apple silicon. On other targets use a compatible inference service
on loopback.
