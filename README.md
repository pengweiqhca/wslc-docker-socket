# wslc-docker-socket

`wslc-docker-socket` exposes a Docker Remote API surface over a Windows named pipe (or loopback TCP), backed by [Microsoft WSL Containers (WSLC)](https://learn.microsoft.com/windows/wsl/containers/). It lets ordinary Docker clients — Docker CLI, Docker.DotNet, Testcontainers .NET, Portainer, container tooling in editors — manage Linux containers on Windows without a Docker daemon.

> [!IMPORTANT]
> WSLC and this adapter are both experimental. Treat this as a local development tool.

> [!NOTE]
> Verified against **WSLC 3.1.0**. WSLC's CLI output is still changing between releases, so re-verify after upgrading.
>
> The service declares Docker API **1.43** (`MinAPIVersion` 1.24) and accepts any `/v{major}.{minor}` prefix, so clients negotiating newer versions (1.44, 1.51, …) still work.

**The design rule:** every endpoint either maps faithfully onto a real WSLC capability, or returns an explicit Docker-style error explaining why it cannot. The adapter never fabricates data or reports a false success. Most of this document is about where that line falls.

---

## Quick Start

```pwsh
dotnet run --project WslcDockerSocket/WslcDockerSocket.csproj --configuration Release
```

The default listener is the named pipe `\\.\pipe\docker_engine` — the same pipe Docker Desktop uses — so clients that look there by default need no configuration:

```pwsh
docker ps
docker images
```

If you change the pipe name, point clients at it explicitly:

```pwsh
$env:DOCKER_HOST = 'npipe://./pipe/my-pipe-name'
```

Pass `--type=trayIcon` to run without a visible console window, behind a system tray icon instead. Console-mode behavior (logging, listeners, everything else) is otherwise unchanged; the icon's context menu can show the console window again or exit the app.

```pwsh
dotnet run --project WslcDockerSocket/WslcDockerSocket.csproj --configuration Release -- --type=trayIcon
```

---

## Key Features

- **Drop-in pipe name.** Listens on Docker's conventional named pipe by default, for the current user only.
- **Docker Compose.** `up`, recreating after a change, `logs`, `exec`, and `down` work for services without volumes, bind mounts, or `build`.
- **Container lifecycle.** Create, start, stop, restart, kill, wait, delete, list, inspect, logs, exec, and copying files in and out.
- **Foreground containers.** `docker run`, `docker run -it`, `docker attach`, and `docker start -ai` work as they do against dockerd.
- **Interactive exec.** `docker exec -it` works as it does against dockerd, with resizing and detach keys.
- **User-defined networks.** Create, connect, disconnect, and delete networks beyond the default bridge.
- **Real image metadata.** Image listings report exact byte sizes and creation timestamps, not WSLC's rounded display text.
- **Docker-shaped listings.** `/containers/json` reports published ports and the container's bridge IP, so UIs like Portainer populate those columns.
- **Automatic host ports.** A client asking for an ephemeral published port gets a real free port allocated for it.
- **Live WSLC state.** Volumes, networks, containers, and images are read from WSLC on demand; nothing is cached or invented.
- **Event stream.** `GET /events` forwards real lifecycle events from `wslc events`.
- **Live pull progress.** `docker pull` shows per-layer download and extraction progress.
- **OpenAPI document** at `/swagger/v1/swagger.json` with Swagger UI, in Debug builds.
- **Honest failures** for anything WSLC cannot back.

---

## Requirements

- Windows with a working WSLC runtime and `wslc` available on `PATH`. Verified against **WSLC 3.1.0** (`wslc version`). `GET /events` needs 3.0.2 or newer; capabilities, IPv6 networks, and the `always` restart policy need 3.0.5; the `on-failure` and `unless-stopped` restart policies need 3.1.0.
- **To run a published build:** the .NET 10 **Windows Desktop Runtime** and **ASP.NET Core Runtime** or newer. Release archives are framework-dependent and need both; the ASP.NET Core Runtime alone is not enough, because the tray icon uses Windows Forms. The app rolls forward across major versions.
- **To build from source:** .NET SDK 10.0.100 or newer (pinned by `global.json`, `rollForward: latestMinor`).
- A real WSLC installation for the Testcontainers tests; the unit and HTTP contract tests do not need one.

---

## Configuration

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `WSLC_DOCKER_SOCKET_PIPE_NAME` | `docker_engine` | Named pipe to listen on. Cannot be empty. |
| `WSLC_DOCKER_SOCKET_DISABLE_NAMED_PIPE` | `false` | Set `true` only when no named pipe may be created. |
| `WSLC_DOCKER_SOCKET_ENABLE_TCP` | `false` | Keeps the loopback TCP listener when container access is turned off. With container access on, which is the default, the listener exists anyway. |
| `WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS` | `false` | Set `true` to keep containers from reaching the engine. The older name `WSLC_DOCKER_SOCKET_DISABLE_HYPERV_TCP` still works. |
| `WSLC_DOCKER_SOCKET_CONTAINER_HOST` | `host.wslc.internal` | Name under which containers reach the loopback address. Change it if `hostLoopback` is changed in the wslc settings. |
| `WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS` | `false` | Set `true` to let other accounts on this machine use the pipe and the TCP port. |
| `WSLC_DOCKER_SOCKET_TCP_PORT` | `2375` | Port of the loopback TCP listener. |
| `WSLC_DOCKER_SOCKET_SESSION` | `wslc-cli-{account}` when elevated, otherwise unset | WSLC session every command runs in. Set it empty to let wslc pick the session for the current process. |

Settings can be supplied as environment variables, command-line switches, or an optional `appsettings.user.json` beside the executable, which is reloaded when it changes.

At least one listener must remain enabled; disabling the pipe while container access is off and TCP is not enabled fails at startup.

> [!WARNING]
> The TCP port is unauthenticated Docker-engine access. It is bound to `127.0.0.1` only, refuses processes of other accounts unless local users are allowed, and refuses requests that a web page could send. Do not forward it to a network.

```pwsh
$env:WSLC_DOCKER_SOCKET_TCP_PORT = '2375'                       # optional; this is the default
# $env:WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS = 'true'    # optional; containers cannot reach the engine
# $env:WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS = 'true'           # optional; other accounts on this machine
```

---

## Usage with Testcontainers .NET

```pwsh
$env:DOCKER_HOST = 'npipe://./pipe/docker_engine'
```

In test code, set `TestcontainersSettings.ResourceReaperPrivilegedModeEnabled = false;` because WSLC does not support privileged containers. A request that only mounts `/var/run/docker.sock` (for example Ryuk) is translated into `DOCKER_HOST=tcp://host.wslc.internal:<tcp-port>` inside that container, unless container access is turned off. The name resolves to the loopback address of this machine, so Ryuk cleanup works without exposing the adapter on any network.

---

## API surface

Available on both unversioned and `/v{major}.{minor}` paths:

| Area | Endpoints |
| --- | --- |
| System | `GET/HEAD /_ping`, `GET /version`, `GET /info`, `GET /events` |
| Images | `GET /images/json`, `GET /images/{name}/json`, `POST /images/create` |
| Containers | `POST /containers/create`, `.../start`, `.../stop`, `.../restart`, `.../rename`, `.../kill`, `.../wait`, `.../attach`, `.../resize`, `GET /containers/json`, `GET /containers/{id}/json`, `GET /containers/{id}/logs`, `HEAD`/`GET`/`PUT /containers/{id}/archive`, `DELETE /containers/{id}` |
| Exec | `POST /containers/{id}/exec`, `POST /exec/{id}/start`, `POST /exec/{id}/resize`, `GET /exec/{id}/json` |
| Volumes | `GET /volumes`, `GET /volumes/{name}` |
| Networks | `GET /networks`, `GET /networks/{id}`, `POST /networks/create`, `POST /networks/{id}/connect`, `POST /networks/{id}/disconnect`, `DELETE /networks/{id}` |

`GET /version` reports this adapter's assembly version plus its Docker API range. That range is a capability declaration, not a probe of a Docker daemon. `GET /info` reports counts from live WSLC state and best-effort local probes (`wslc version`, the default distribution's kernel release, and `/proc/meminfo`); a failed probe yields an empty string or zero rather than a fabricated value.

---

## Explicit compatibility limits

These return a Docker-style `501 Not Implemented` with the reason in the message, because WSLC exposes no equivalent:

| Request | Why it cannot be mapped |
| --- | --- |
| `GET /events` filters other than `container`, `event`, `image`, `label`, `network`, `type`, and `volume` | They cannot be passed on, and ignoring one would return events the client asked to leave out. |
| `GET /images/{name}/history` | WSLC reports no per-layer build history. Inspect exposes only layer digests, without the per-layer command, size, or timestamp Docker's response requires. |
| Bind, volume, and tmpfs mounts | Mount semantics are not mapped. |
| Docker-socket mounts | Unsupported in general; only the sole `/var/run/docker.sock` mount shape is translated to `DOCKER_HOST=tcp://...`, unless container access is turned off. |
| `host`/`none` network modes, `container:<id>` network sharing | wslc has no equivalent to joining another container's network namespace or opting out of networking entirely. |
| Attaching to more than one network at container creation, container links (`Links`), IPv6 endpoint addresses | wslc's `container create`/`network connect` take a single `--network`/`--ip`/`--network-alias` set; it has no `--link` equivalent for `container create` and no IPv6 address assignment option. |
| Attachable custom networks, more than one IPAM config block per network | `wslc network create` has no `--attachable` switch, and only a single `--subnet`/`--gateway`/`--ip-range` set. |
| Privileged containers and execs | Not mapped. |
| Environment entries without `=` at container creation | Docker uses them to unset a variable, which wslc cannot do. Passing the bare name on would copy the adapter's own value into the container. |
| `Volumes`, `NetworkDisabled`, and `HostConfig` settings such as `ExtraHosts`, `Init`, `SecurityOpt`, `Sysctls`, `Devices`, `GroupAdd`, `ReadonlyRootfs`, `PidMode`, CPU shares/quota/sets, or `PidsLimit` | wslc has no flag for them, and dropping one would start a container that behaves differently from the request. |
| `Healthcheck.StartInterval` | wslc has no start interval. |
| `DeviceRequests` other than all GPUs | wslc only has `--gpus all`. |
| `POST /containers/{id}/attach` without a connection upgrade, and `.../attach/ws` | Only the upgraded attach that Docker's CLI and SDKs send is served. |
| Multiple host bindings per container port, host-IP-specific and IPv6 bindings, protocols other than TCP/UDP | WSLC publishing cannot express them. |
| Registry credentials | WSLC's `image pull` has no authentication option. |

Registry auth is classified locally before any CLI call: an anonymous envelope (absent, literal `null`, or JSON whose credential fields are all empty) is accepted for pulls; a malformed value is rejected with `400`; username/password and identity/registry tokens are rejected with `501` and are never logged or forwarded.

Unknown endpoints return Docker's `404` shape with `endpoint not implemented: <method> <path>`, which makes missing surface easy to spot in logs.

---

## How it maps onto WSLC

All state comes from the `wslc` CLI. Where wslc has no command for something, or its command cannot serve it, the request goes to the dockerd inside the session: logs, exec, attach, wait, terminal resizing, and copying files in and out.

**Sessions.** wslc derives its default session name from the account *and* the elevation level, so an elevated process gets a separate `wslc-cli-admin-<account>` session with its own containers. An elevated adapter therefore selects `wslc-cli-<account>` explicitly, and an unelevated one leaves the choice to wslc, which picks that same session, so both see the same containers. `WSLC_DOCKER_SOCKET_SESSION` overrides either. `--session` is passed before the subcommand, since wslc rejects it afterwards. An unelevated process cannot attach to an elevated session at all: that fails with `ERROR_ELEVATION_REQUIRED`.

Sessions are only ever *selected*, never created: `--session` on a name that does not exist fails with `WSLC_E_SESSION_NOT_FOUND`. A session comes into existence implicitly, created by the first wslc command an account runs without naming one. The `wslc-cli-*` names are reserved for that mechanism — creating one through the `Microsoft.WSL.Containers` SDK fails, so the adapter cannot bring its own session up that way either.

After a reboot the session therefore does not exist yet. The reliable fix is outside the adapter: **run one wslc command at logon**, for example a scheduled task executing `wslc ps`, which creates `wslc-cli-<account>` before anything asks for it.

```pwsh
# Run once at logon so the session exists before the adapter serves a request.
schtasks /create /tn "wslc session" /tr "wslc ps" /sc onlogon /f
```

The adapter also recovers on its own if that has not happened: on `WSLC_E_SESSION_NOT_FOUND` it runs one read-only command without the session, which creates the current token's default session, then retries. That works only when the adapter runs under the account the session is named for. If the session still does not exist — an elevated or service account cannot create another account's session — it logs a warning once and continues in whichever session wslc defaults to rather than refusing every request. Running unelevated as that account the two are the same session and nothing changes; for an elevated or service account they differ, which is what the warning is for.

Note that a logon task only helps after logon. An adapter started as a service at boot still answers requests made before you sign in from the fallback session.

**CLI output is a moving target.** WSLC 2.9.10 aligned `wslc container list --format json` with Docker's CLI: `Id` became `ID`, `Name` became `Names`, `State` and `CreatedAt` became text, and IDs are now abbreviated while `container create` and inspect still report the full digest. The list reader accepts both shapes, and identifiers are matched on a prefix in either direction so short and full IDs both resolve. Expect to re-verify against a real installation after every WSLC upgrade; fake-driven tests cannot detect this kind of drift.

**Image sizes and timestamps.** `wslc image list` renders these for humans (`146MB`, `2026-08-25 08:48:50 +0800 GMT+8`), which is lossy and not what Docker clients parse. The adapter therefore issues a single batched `wslc image inspect <id> <id> … --format json` per listing and takes exact byte counts and RFC3339 timestamps from it. If an image is missing from that payload — for example, removed between the two calls — the rendered list values are kept rather than failing the whole listing.

**Container ports and addresses.** `/containers/json` similarly resolves published ports and the bridge IP from one batched `wslc container inspect`, since the list output carries no network address. Single-container lookups and `/info` deliberately use the cheap listing so they never trigger a full inspect sweep.

**Image pull progress.** wslc reports byte counts only when it draws to a terminal; redirected to a pipe it prints bare status lines that arrive when the command exits. `POST /images/create` therefore runs `wslc image pull` on a Windows pseudo console, rebuilds the lines wslc redraws, and streams them as Docker progress messages. A failure before the first message is returned as an HTTP error, a later one as an `errorDetail` message inside the stream.

**Creating from a missing image.** Containers are created with `--pull never`, so a missing image is answered with `404`, as Docker does. `docker run` and `docker create` then pull it themselves, showing progress, and retry.

**Container settings.** The working directory, user, domain name, stop signal and timeout, open stdin, and health check become the matching `wslc container create` flags, as do the restart policy, capabilities, memory, CPUs, shared memory size, ulimits, DNS settings, `PublishAllPorts`, and a request for all GPUs. wslc takes a health check as a shell command only, so the arguments of a `CMD` check are quoted into one, which needs `/bin/sh` in the image. As in Docker, a restart policy cannot be combined with `AutoRemove`.

**Reaching dockerd.** Each connection to the dockerd inside the WSLC session is a `wslc system session run docker system dial-stdio` process. The container is resolved through wslc first, so only containers wslc knows are served, and only known fields and parameters are passed on. Containers are still created, started, stopped, killed, and removed through wslc, which owns their published ports.

> [!NOTE]
> WSLC does not document access to its dockerd. A release that drops the session's `docker` CLI or `system session run` would break logs, exec, attach, wait, resizing, and file copying. Listing, inspect, and the container lifecycle would keep working.

**Exec and attach.** An upgraded `POST /exec/{id}/start` or `POST /containers/{id}/attach` is relayed byte for byte in both directions, so terminals, input, resizing, detach keys, and exit codes behave as with dockerd. Privileged execs are rejected, and only an id of the engine's own shape is put into a request path. As with Docker, a client that disconnects does not stop the process in the container.

**Terminals.** `Tty` becomes `container create --tty`. wslc's inspect omits `Tty` and `OpenStdin`, which Docker's clients read to decide how to attach and print, so both are added from dockerd.

**Wait and signals.** `POST /containers/{id}/wait` is forwarded with its `condition`. `docker run` waits before it starts the container, so the response headers are sent at once and the exit code follows. `POST /containers/{id}/kill` maps to `wslc container kill --signal`, which is also how `docker run` passes Ctrl+C on to a container without a terminal.

**Named pipe.** The pipe is created in message mode, as dockerd's is. Over a named pipe Docker's clients signal the end of their input with an empty message, without which `docker exec -i` would never see its input end.

**Removing volumes.** `DELETE /containers/{id}?v=true` adds `--volumes`, which removes the container's anonymous volumes along with it.

**Archive upload.** `wslc container cp -` cuts off an archive that arrives through a pipe, so `PUT /containers/{id}/archive` is forwarded to the dockerd inside the session, together with `noOverwriteDirNonDir` and `copyUIDGID`; `HEAD` on the same path, which `docker cp` asks first, is forwarded too. The tar is streamed, never extracted on the host or buffered to disk, and has no size limit. `GET` on the path copies out of the container the same way. Paths must be absolute and free of control characters.

**Renaming.** wslc has no rename, so `POST /containers/{id}/rename` is forwarded to dockerd. wslc's commands resolve the new name afterwards, but its listing keeps the old one; the adapter remembers the new name and reads it again from inspect when it starts. `wslc container list` itself keeps showing the old name until the WSLC session restarts.

**Networks.** A volume or network is matched by its exact name, and a network also by the start of its id. Listed containers carry the ids of their networks, without which Compose would recreate them on every `up`.

**Ephemeral ports.** WSLC requires an explicit nonzero host port, so a Docker request for port `0` or an unspecified host port has a free TCP port allocated before the publish argument is built.

**API version prefix.** A leading `/v{major}.{minor}` is moved into `PathBase` by middleware ahead of routing, so each endpoint is registered once. Error messages and logs still report the client's original path.

**AutoRemove.** `HostConfig.AutoRemove` maps to `container create --rm`. WSLC may remove the container promptly once its init process exits, after which inspect, logs, wait, and delete can return `404`. Clients needing post-exit state must set `AutoRemove` to `false`.

**Logs and streaming.** `GET /containers/{id}/logs` is forwarded to dockerd, which keeps the logs, so `tail`, `since` and `until` down to the nanosecond, `timestamps`, `details`, `follow`, and the order of stdout and stderr behave as Docker's do; `wslc container logs` drops the fraction of a time bound. Container output uses Docker's raw multiplexed stream, unless the container has a terminal. Logs, exec, and attach are all streamed live.

**Lifecycle ownership.** Containers remain WSLC workloads after the adapter stops. Shutdown releases the adapter's own handles without deleting containers or terminating a WSLC session, so it can run as a long-lived management endpoint rather than only as a test helper.

**Restart.** `POST /containers/{id}/restart` maps straight onto `wslc container restart`, which (like Docker's own restart) stops and starts the container regardless of its current state; Docker's `t` query parameter becomes `--timeout`.

**User-defined networks.** WSLC 3.0 added real `network create`/`connect`/`disconnect` commands, so these are no longer limited to the default bridge network. `POST /networks/create` maps `Driver`, `Internal`, `EnableIPv6`, and the first `IPAM.Config` entry's `Subnet`/`Gateway`/`IPRange` onto `wslc network create`'s matching flags. An IPv6 network usually needs an IPv6 `Subnet`, because WSLC may have no default pool to take one from. A container can join exactly one additional network at creation time, through either `HostConfig.NetworkMode` (just the name) or `NetworkingConfig.EndpointsConfig` (name plus its `IPAMConfig.IPv4Address` and `Aliases`), both translating to `--network`/`--ip`/`--network-alias` on `container create`. `POST /networks/{id}/connect` and `.../disconnect` map onto the equivalent `wslc network connect`/`disconnect` commands after resolving the network and container by id or name.

**Events.** `GET /events` forwards `wslc events --format json`, whose documents already have Docker's event shape, one per line. `since` and `until` are passed to `--since` and `--until`, and `filters` becomes repeated `--filter key=value` flags.

---

## Build and test

```pwsh
dotnet restore WslcDockerSocket.slnx
dotnet build WslcDockerSocket.slnx --configuration Release --no-restore
dotnet WslcDockerSocket.Tests/bin/Release/net10.0-windows/WslcDockerSocket.Tests.dll -noLogo -parallelMode none
```

The suite mixes three kinds of test:

- **Unit and protocol tests** cover port parsing, stream framing, registry-auth classification, and CLI command vectors against a recording fake. No WSLC required.
- **HTTP contract tests** run the real application on an in-process pipe and assert Docker's status codes and error payloads. No WSLC required.
- **Testcontainers tests** start real Redis, Kafka, and RocketMQ containers through an in-process adapter, so they need a working WSLC installation and will pull images on first run. They dominate the roughly 70-second runtime.

Run one class at a time with `-class`, for example:

```pwsh
dotnet WslcDockerSocket.Tests/bin/Release/net10.0-windows/WslcDockerSocket.Tests.dll -noLogo -parallelMode none -class WslcDockerSocket.Tests.DockerApiContractTest
```

Because the tests bind a named pipe, an interrupted run can leave a host process holding it and the next run fails with `address already in use`. Terminate the leftover test host and re-run.

---

## Security and limitations

- Intended for local development and experimentation.
- The adapter authenticates nothing. The named pipe and the TCP port are limited to the account it runs as, and any process of that account, including a container that reaches the TCP port, has full control over WSLC containers.
- The TCP check relies on WSLC carrying container connections in a process of the same account, as it did on the machine this was verified on. If containers are refused, the log says so; `WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS=true` lifts the check.
- Docker API coverage is partial by design; see the limits above.
- Client UIs will show gaps for data WSLC does not expose.

---

## License

MIT.

---

## Acknowledgements

- Built on [Microsoft WSL Containers](https://learn.microsoft.com/windows/wsl/containers/).
- README structure inspired by [socktainer](https://github.com/socktainer/socktainer), which does the same job for Apple's containerization libraries on macOS.
