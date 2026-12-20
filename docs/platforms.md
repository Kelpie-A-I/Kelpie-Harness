# Platform setup

The backend runs on .NET 10. HTTP sessions, decisions, provider adapters and
the agent loop can run without local execution tools. Choose a worker before
using workspace files, confined Bash or C# Code Mode.

| Host | Default isolated worker | Explicit FullAccess Bash | Managed local model |
| --- | --- | --- | --- |
| Linux | bubblewrap and util-linux with user namespaces | /bin/bash | x64 and Arm64 |
| Windows | Docker Desktop in Linux container mode | Git for Windows in Program Files | x64 and Arm64 |
| macOS | Docker Desktop in Linux container mode | /bin/bash | Apple silicon |

Other .NET hosts require a compatible Docker CLI and local Linux container
engine for isolated execution. For unlisted CPU targets, run a compatible
inference service on loopback as described in the README. The platform table
describes implementation targets. Test on the destination machine before deployment.

## Docker setup

Use a trusted local Docker context with access to the published ScriptWorker
directory, the system temporary directory and the dedicated project directory.
Use real absolute paths without links. On macOS use /private/var instead of
/var for temporary workspaces. On Windows use a local drive shared with Docker.
Use forward slashes in tool requests. Avoid commas and quotes in mount sources.

Pull the pinned multi-platform runtime image once from the host.

```sh
docker pull mcr.microsoft.com/dotnet/runtime@sha256:3060a8127b75c80630db14cd7387cab7edab7dd8f51468baf37e03f7aceda7f8
```

Set `KELPIE_RUNNER=docker` to select Docker on Linux. Set
`KELPIE_CONTAINER_USER` to a container UID:GID matching the shared files
when needed. Account for user namespace mappings. The default is the image
user. Use a dedicated workspace with no sensitive data or host sockets.

Each call gets a fresh Linux container. The worker has no external network,
a read-only container filesystem, temporary scratch space, dropped capabilities
and no Docker socket. Only file and shell tools mount the workspace. The C#
worker communicates with the harness through standard streams. Docker receives
memory and process limits. Their enforcement depends on engine cgroup support.
The host waits up to 30 seconds for container creation before starting the
execution deadline. Cleanup can take additional time. A missing runtime or
image causes isolated calls to fail. The worker never pulls an image on demand.

Run `dotnet run -c Release --project Checks` to exercise the complete setup.
Windows symlink checks require permission to create symbolic links. Only the
explicitly authorized FullAccess Bash tool executes a host shell.

For an SDK-only smoke test, use `dotnet run -c Release --project Checks -- --portable`.
This runs the core and integration fixtures without launching sandbox workers.
The platform workflow runs this subset on Windows, macOS and Linux. Its Linux
job also runs the complete suite in Docker. Desktop Docker integration still
requires a full run on each target host.
