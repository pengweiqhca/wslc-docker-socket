# wslc-docker-socket

简体中文 | [English](README.md)

`wslc-docker-socket` 基于 [Microsoft WSL Containers (WSLC)](https://learn.microsoft.com/windows/wsl/containers/)，通过 Windows 命名管道（或环回 TCP）提供 Docker Remote API。Docker CLI、Docker.DotNet、Testcontainers .NET、Portainer 以及编辑器中的容器工具等常见 Docker 客户端，都可以借此在 Windows 上管理 Linux 容器，而无需 Docker daemon。

> [!IMPORTANT]
> WSLC 和本适配器目前均为实验性项目。请将其作为本地开发工具使用。

> [!NOTE]
> 已针对 **WSLC 3.1.0** 验证。WSLC 的 CLI 输出仍可能随版本变化，升级后请重新验证。
>
> 服务声明 Docker API **1.43**（`MinAPIVersion` 为 1.24），并接受任意 `/v{major}.{minor}` 前缀，因此协商较新版本（如 1.44、1.51）的客户端也可以使用。

**设计原则：** 每个端点要么忠实映射到实际的 WSLC 能力，要么明确返回 Docker 风格错误并说明原因。适配器不会伪造数据，也不会谎报成功。本文主要说明它支持与不支持的边界。

---

## 快速开始

```pwsh
dotnet run --project WslcDockerSocket/WslcDockerSocket.csproj --configuration Release
```

默认监听 Docker Desktop 使用的命名管道 `\\.\pipe\docker_engine`。默认查找该管道的客户端无需额外配置：

```pwsh
docker ps
docker images
```

若修改管道名称，请显式告知客户端：

```pwsh
$env:DOCKER_HOST = 'npipe://./pipe/my-pipe-name'
```

添加 `--type=trayIcon` 可在不显示控制台窗口的情况下运行，并显示系统托盘图标。除此之外，日志、监听器等行为与控制台模式相同；可通过托盘菜单重新显示控制台或退出程序。

```pwsh
dotnet run --project WslcDockerSocket/WslcDockerSocket.csproj --configuration Release -- --type=trayIcon
```

---

## 主要功能

- **即插即用的管道名称。** 默认监听 Docker 常用命名管道，且仅限当前用户访问。
- **Docker Compose。** 对不使用卷、绑定挂载或 `build` 的服务，支持 `up`、变更后重建、`logs`、`exec` 和 `down`。
- **容器生命周期管理。** 支持创建、启动、停止、重启、终止、等待、删除、列表、检查、日志、exec 以及容器内外文件复制。
- **前台容器。** `docker run`、`docker run -it`、`docker attach` 和 `docker start -ai` 的行为与连接 dockerd 时一致。
- **交互式 exec。** `docker exec -it` 支持终端调整大小和分离快捷键。
- **自定义网络。** 除默认 bridge 外，还可创建、连接、断开和删除网络。
- **准确的镜像元数据。** 镜像列表返回精确字节大小和创建时间，而非 WSLC 四舍五入后的显示文本。
- **Docker 格式的列表。** `/containers/json` 返回已发布端口和容器 bridge IP，使 Portainer 等 UI 能正确填充对应列。
- **自动分配主机端口。** 客户端请求动态发布端口时，会分配一个真实可用端口。
- **实时 WSLC 状态。** 按需从 WSLC 读取卷、网络、容器和镜像，不缓存或编造数据。
- **事件流。** `GET /events` 转发 `wslc events` 返回的真实生命周期事件。
- **实时拉取进度。** `docker pull` 展示每层镜像的下载和解压进度。
- **OpenAPI 文档。** Debug 构建提供 `/swagger/v1/swagger.json` 和 Swagger UI。
- **明确报告不支持的操作。**

---

## 环境要求

- Windows、可正常运行的 WSLC 运行时，以及位于 `PATH` 中的 `wslc`。已针对 **WSLC 3.1.0**（`wslc version`）验证。`GET /events` 需要 3.0.2 或更高版本；Capabilities、IPv6 网络和 `always` 重启策略需要 3.0.5；`on-failure` 和 `unless-stopped` 重启策略需要 3.1.0。
- **运行已发布版本：** .NET 10 **Windows Desktop Runtime** 和 **ASP.NET Core Runtime**，或更高版本。Release 压缩包依赖框架，因此两者都必须安装；仅安装 ASP.NET Core Runtime 不够，因为托盘图标使用 Windows Forms。应用支持滚动到更高主版本。
- **从源码构建：** .NET SDK 10.0.100 或更高版本（由 `global.json` 固定，`rollForward: latestMinor`）。
- Testcontainers 测试需要真实的 WSLC 安装；单元测试和 HTTP 契约测试不需要。

---

## 配置

| 环境变量 | 默认值 | 用途 |
| --- | --- | --- |
| `WSLC_DOCKER_SOCKET_PIPE_NAME` | `docker_engine` | 要监听的命名管道名称。不能为空。 |
| `WSLC_DOCKER_SOCKET_DISABLE_NAMED_PIPE` | `false` | 仅在必须禁止创建命名管道时设为 `true`。 |
| `WSLC_DOCKER_SOCKET_ENABLE_TCP` | `false` | 在关闭容器访问时仍保留环回 TCP 监听器。默认开启容器访问时，无论如何都会创建该监听器。 |
| `WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS` | `false` | 设为 `true` 可阻止容器访问引擎。旧名称 `WSLC_DOCKER_SOCKET_DISABLE_HYPERV_TCP` 仍可使用。 |
| `WSLC_DOCKER_SOCKET_CONTAINER_HOST` | `host.wslc.internal` | 容器访问环回地址时使用的主机名。若更改 wslc 设置中的 `hostLoopback`，请相应修改此项。 |
| `WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS` | `false` | 设为 `true` 可允许本机其他账户使用命名管道和 TCP 端口。 |
| `WSLC_DOCKER_SOCKET_TCP_PORT` | `2375` | 环回 TCP 监听器的端口。 |
| `WSLC_DOCKER_SOCKET_SESSION` | 提权时为 `wslc-cli-{account}`，否则未设置 | 所有命令使用的 WSLC session。设为空值可让 wslc 为当前进程选择 session。 |

设置可以通过环境变量、命令行开关或可选的 `appsettings.user.json` 提供。该文件应放在可执行文件旁边；文件变更后会自动重新加载。

至少必须保留一个监听器。如果同时禁用管道、关闭容器访问且未启用 TCP，程序会在启动时失败。

> [!WARNING]
> TCP 端口提供未经身份验证的 Docker 引擎访问。它仅绑定到 `127.0.0.1`，默认拒绝其他账户的进程，并拒绝可能由网页发起的请求。不要将其转发到网络。

```pwsh
$env:WSLC_DOCKER_SOCKET_TCP_PORT = '2375'                       # 可选；默认值
# $env:WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS = 'true'    # 可选；容器无法访问引擎
# $env:WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS = 'true'           # 可选；允许本机其他账户
```

---

## 与 Testcontainers .NET 一起使用

```pwsh
$env:DOCKER_HOST = 'npipe://./pipe/docker_engine'
```

在测试代码中，将 `TestcontainersSettings.ResourceReaperPrivilegedModeEnabled = false;`，因为 WSLC 不支持特权容器。若请求只挂载 `/var/run/docker.sock`（例如 Ryuk），且容器访问未关闭，适配器会将该挂载转换为容器内的 `DOCKER_HOST=tcp://host.wslc.internal:<tcp-port>`。该名称解析到本机环回地址，因此 Ryuk 无需将适配器暴露到任何网络也能清理资源。

---

## API 范围

以下端点同时支持无版本前缀和 `/v{major}.{minor}` 前缀：

| 范围 | 端点 |
| --- | --- |
| 系统 | `GET/HEAD /_ping`、`GET /version`、`GET /info`、`GET /events` |
| 镜像 | `GET /images/json`、`GET /images/{name}/json`、`POST /images/create` |
| 容器 | `POST /containers/create`、`.../start`、`.../stop`、`.../restart`、`.../rename`、`.../kill`、`.../wait`、`.../attach`、`.../resize`、`GET /containers/json`、`GET /containers/{id}/json`、`GET /containers/{id}/logs`、`HEAD`/`GET`/`PUT /containers/{id}/archive`、`DELETE /containers/{id}` |
| Exec | `POST /containers/{id}/exec`、`POST /exec/{id}/start`、`POST /exec/{id}/resize`、`GET /exec/{id}/json` |
| 卷 | `GET /volumes`、`GET /volumes/{name}` |
| 网络 | `GET /networks`、`GET /networks/{id}`、`POST /networks/create`、`POST /networks/{id}/connect`、`POST /networks/{id}/disconnect`、`DELETE /networks/{id}` |

`GET /version` 返回适配器程序集版本和 Docker API 版本范围。该范围是能力声明，并非对 Docker daemon 的探测。`GET /info` 返回实时 WSLC 状态中的计数，以及尽力执行的本机探测结果（`wslc version`、默认发行版的内核版本和 `/proc/meminfo`）；探测失败时返回空字符串或零，不会伪造数据。

---

## 明确的兼容性限制

WSLC 没有对应能力的请求会返回 Docker 风格的 `501 Not Implemented`，并在错误消息中说明原因：

| 请求或功能 | 无法映射的原因 |
| --- | --- |
| `GET /events` 中除 `container`、`event`、`image`、`label`、`network`、`type`、`volume` 外的过滤条件 | 无法传递这些过滤条件；忽略它们会返回客户端明确要求排除的事件。 |
| `GET /images/{name}/history` | WSLC 不提供逐层构建历史。Inspect 只暴露层摘要，不包含 Docker 响应所需的逐层命令、大小和时间戳。 |
| 绑定挂载、卷挂载和 tmpfs 挂载 | 不支持映射其挂载语义。 |
| Docker socket 挂载 | 通常不支持；只有单独挂载 `/var/run/docker.sock` 这一特定形式会被转换为 `DOCKER_HOST=tcp://...`，且容器访问不能处于关闭状态。 |
| `host`/`none` 网络模式、`container:<id>` 网络共享 | wslc 无法加入另一个容器的网络命名空间，也无法完全禁用网络。 |
| 创建容器时连接多个网络、容器链接（`Links`）、IPv6 端点地址 | `wslc container create`/`network connect` 只接受一组 `--network`/`--ip`/`--network-alias`；创建容器没有 `--link` 等价选项，也没有 IPv6 地址分配选项。 |
| 可附加的自定义网络、每个网络多个 IPAM 配置块 | `wslc network create` 没有 `--attachable` 开关，且仅接受一组 `--subnet`/`--gateway`/`--ip-range`。 |
| 特权容器和特权 exec | 无法映射。 |
| 创建容器时不含 `=` 的环境变量条目 | Docker 会用它取消设置变量，而 wslc 无法做到。直接传递裸变量名会把适配器自身的变量值复制到容器中。 |
| `Volumes`、`NetworkDisabled` 以及 `HostConfig` 中的 `ExtraHosts`、`Init`、`SecurityOpt`、`Sysctls`、`Devices`、`GroupAdd`、`ReadonlyRootfs`、`PidMode`、CPU shares/quota/sets、`PidsLimit` 等设置 | wslc 没有对应开关；忽略设置会导致容器行为与请求不符。 |
| `Healthcheck.StartInterval` | wslc 不支持启动间隔。 |
| 除“全部 GPU”以外的 `DeviceRequests` | wslc 仅支持 `--gpus all`。 |
| 未升级连接的 `POST /containers/{id}/attach` 和 `.../attach/ws` | 仅支持 Docker CLI 和 SDK 使用的升级连接形式。 |
| 每个容器端口多个主机绑定、指定主机 IP 或 IPv6 的绑定，以及 TCP/UDP 以外的协议 | WSLC 的端口发布无法表达这些设置。 |
| Registry 凭据 | WSLC 的 `image pull` 没有身份验证选项。 |

Registry 身份验证信息会在调用 CLI 前于本地分类：缺失、字面值 `null` 或凭据字段全为空的 JSON 均视为匿名请求并允许拉取；格式错误的值返回 `400`；用户名/密码及 identity/registry token 返回 `501`，且不会被记录或转发。

未知端点返回 Docker 的 `404` 格式，并附带 `endpoint not implemented: <method> <path>`，便于从日志中发现缺失的 API。

---

## 与 WSLC 的映射方式

所有状态均来自 `wslc` CLI。若 wslc 没有对应命令，或其命令无法满足请求，则会转发给 session 内的 dockerd：日志、exec、attach、wait、终端调整大小以及容器内外文件复制。

**Sessions。** wslc 会根据账户和提权状态生成默认 session 名称，因此提权进程会使用独立的 `wslc-cli-admin-<account>` session，并拥有不同的容器。提权运行的适配器会显式选择 `wslc-cli-<account>`；未提权运行时则让 wslc 自动选择同一个 session。`WSLC_DOCKER_SOCKET_SESSION` 可覆盖上述行为。由于 wslc 会拒绝放在子命令之后的 `--session`，适配器会在子命令之前传递它。未提权进程无法连接提权 session，操作会因 `ERROR_ELEVATION_REQUIRED` 失败。

适配器只会**选择** session，不会创建 session：指定不存在的 `--session` 会导致 `WSLC_E_SESSION_NOT_FOUND`。session 会由账户首次运行未指定 session 的 wslc 命令时隐式创建。`wslc-cli-*` 名称保留给此机制；通过 `Microsoft.WSL.Containers` SDK 创建此类 session 会失败，因此适配器也无法通过该方式创建 session。

重启后 session 尚不存在。可靠的处理方式是在登录时运行一次 wslc 命令，例如创建一个计划任务执行 `wslc ps`，确保在请求到来前创建 `wslc-cli-<account>`：

```pwsh
# 登录时运行一次，确保适配器处理请求前 session 已存在。
schtasks /create /tn "wslc session" /tr "wslc ps" /sc onlogon /f
```

如果尚未设置该任务，适配器也会尝试自行恢复：遇到 `WSLC_E_SESSION_NOT_FOUND` 时，先不指定 session 执行一次只读命令，以创建当前令牌的默认 session，然后重试。这只在适配器以 session 所属账户运行时有效。如果 session 仍不存在（例如提权账户或服务账户无法创建另一个账户的 session），适配器只记录一次警告，并继续使用 wslc 默认选择的 session，而不是拒绝所有请求。以该账户未提权运行时，两个 session 相同，行为不变；以提权或服务账户运行时则不同，这正是警告的原因。

请注意，登录任务只能在登录后发挥作用。若适配器作为服务在启动时运行，用户登录前发出的请求仍会使用回退 session。

**CLI 输出可能变化。** WSLC 2.9.10 将 `wslc container list --format json` 调整为与 Docker CLI 一致：`Id` 改为 `ID`、`Name` 改为 `Names`、`State` 和 `CreatedAt` 改为文本，且 ID 变为缩写形式，而 `container create` 和 inspect 仍返回完整摘要。列表读取器兼容两种格式，并通过双向前缀匹配解析短 ID 和完整 ID。每次升级 WSLC 后都应使用真实安装重新验证；基于伪造数据的测试无法发现此类漂移。

**镜像大小和时间戳。** `wslc image list` 面向人类显示这些信息（如 `146MB`、`2026-08-25 08:48:50 +0800 GMT+8`），精度有损，不适合 Docker 客户端解析。因此适配器会在每次列表操作中批量调用一次 `wslc image inspect <id> <id> … --format json`，并读取精确字节数和 RFC3339 时间戳。若镜像未出现在该结果中（例如两次调用之间被删除），则保留列表中的显示值，不会导致整个列表操作失败。

**容器端口和地址。** `/containers/json` 同样通过一次批量 `wslc container inspect` 获取已发布端口和 bridge IP，因为列表输出不包含网络地址。单容器查询和 `/info` 则有意使用开销较低的列表命令，避免完整 inspect 扫描。

**镜像拉取进度。** wslc 只有在终端中运行时才会报告字节数；输出重定向到管道后，只会在命令退出时输出不带进度的状态行。因此 `POST /images/create` 会在 Windows 伪终端中运行 `wslc image pull`，重建 wslc 重绘的行，并将其作为 Docker 进度消息流式发送。首条消息前发生的失败会作为 HTTP 错误返回；之后发生的失败会作为流中的 `errorDetail` 消息返回。

**从缺失的镜像创建容器。** 创建容器时会使用 `--pull never`，因此缺失镜像会像 Docker 一样返回 `404`。随后 `docker run` 和 `docker create` 会自行拉取镜像、显示进度并重试。

**容器设置。** 工作目录、用户、域名、停止信号及超时、打开的 stdin 和健康检查会映射到对应的 `wslc container create` 参数；重启策略、Capabilities、内存、CPU、共享内存大小、ulimits、DNS 设置、`PublishAllPorts` 和请求全部 GPU 也会映射。wslc 的健康检查只接受 shell 命令，因此 `CMD` 检查的参数会被引用并合并为一条命令；这要求镜像中存在 `/bin/sh`。与 Docker 相同，重启策略不能与 `AutoRemove` 同时使用。

**连接 dockerd。** 每个到 WSLC session 内 dockerd 的连接，都会启动一个 `wslc system session run docker system dial-stdio` 进程。适配器先通过 wslc 解析容器，因此只服务 wslc 可识别的容器，并且只转发已知字段和参数。容器仍由 wslc 创建、启动、停止、终止和删除；已发布端口也由 wslc 管理。

> [!NOTE]
> WSLC 未公开说明如何访问其 dockerd。如果某个版本移除了 session 中的 `docker` CLI 或 `system session run`，日志、exec、attach、wait、终端调整大小和文件复制将无法工作。列表、inspect 和容器生命周期管理仍可正常使用。

**Exec 和 attach。** 升级连接后的 `POST /exec/{id}/start` 或 `POST /containers/{id}/attach` 会在两个方向逐字节中继，因此终端、输入、调整大小、分离快捷键和退出代码与 dockerd 的行为一致。特权 exec 会被拒绝；仅符合引擎自身 ID 格式的标识符会被放入请求路径。与 Docker 一样，客户端断开连接不会停止容器中的进程。

**终端。** `Tty` 会映射为 `container create --tty`。wslc 的 inspect 不包含 `Tty` 和 `OpenStdin`，但 Docker 客户端需要它们来决定如何 attach 和输出，因此适配器会从 dockerd 补充这两个字段。

**等待和信号。** `POST /containers/{id}/wait` 会连同 `condition` 一起转发。`docker run` 会在启动容器前等待，因此响应头会立即发送，随后返回退出代码。`POST /containers/{id}/kill` 映射为 `wslc container kill --signal`；`docker run` 也通过此方式在没有终端时向容器传递 Ctrl+C。

**命名管道。** 管道以消息模式创建，与 dockerd 相同。通过命名管道通信时，Docker 客户端会用空消息表示输入结束；否则 `docker exec -i` 将无法获知输入已结束。

**删除卷。** `DELETE /containers/{id}?v=true` 会添加 `--volumes`，从而同时删除容器的匿名卷。

**归档上传。** `wslc container cp -` 会截断通过管道传入的归档，因此 `PUT /containers/{id}/archive` 会转发到 session 内的 dockerd，并一并传递 `noOverwriteDirNonDir` 和 `copyUIDGID`。`docker cp` 首先请求的同一路径 `HEAD` 也会转发。tar 内容会直接流式传输，不会在主机上解压或缓冲到磁盘，也没有大小限制。该路径的 `GET` 同样会从容器中复制文件。路径必须为绝对路径且不能包含控制字符。

**重命名。** wslc 不支持重命名，因此 `POST /containers/{id}/rename` 会转发到 dockerd。之后 wslc 命令可以解析新名称，但列表仍保留旧名称；适配器会记住新名称，并在启动时从 inspect 重新读取。WSLC session 重启前，`wslc container list` 本身仍会显示旧名称。

**网络。** 卷或网络通过精确名称匹配，网络还支持按 ID 前缀匹配。容器列表会包含网络 ID；如果缺少这些 ID，Compose 会在每次 `up` 时重新创建网络。

**动态端口。** WSLC 要求主机端口明确且非零，因此 Docker 请求端口 `0` 或未指定主机端口时，适配器会先分配一个可用 TCP 端口，再构建发布参数。

**API 版本前缀。** 路由之前的中间件会将开头的 `/v{major}.{minor}` 移至 `PathBase`，因此每个端点只需注册一次。错误消息和日志仍会显示客户端原始路径。

**AutoRemove。** `HostConfig.AutoRemove` 映射为 `container create --rm`。WSLC 可能在容器 init 进程退出后立即删除容器，之后 inspect、日志、wait 和 delete 都可能返回 `404`。需要在退出后读取容器状态的客户端应设置 `AutoRemove` 为 `false`。

**日志和流式传输。** `GET /containers/{id}/logs` 会转发给 dockerd，由 dockerd 保留日志，因此 `tail`、精确到纳秒的 `since`/`until`、`timestamps`、`details`、`follow` 以及 stdout 和 stderr 的顺序都与 Docker 一致；`wslc container logs` 会丢弃时间边界的小数部分。除非容器使用终端，容器输出会采用 Docker 原始多路复用流格式。日志、exec 和 attach 都会实时流式传输。

**生命周期归属。** 适配器停止后，容器仍是 WSLC 工作负载。关闭时只释放适配器自身的句柄，不会删除容器或终止 WSLC session，因此适配器可以作为长期运行的管理端点，而不仅是测试辅助工具。

**重启。** `POST /containers/{id}/restart` 直接映射到 `wslc container restart`；与 Docker 一样，无论容器当前状态如何都会停止并重新启动。Docker 的 `t` 查询参数会映射为 `--timeout`。

**自定义网络。** WSLC 3.0 增加了真正的 `network create`/`connect`/`disconnect` 命令，因此网络操作不再局限于默认 bridge。`POST /networks/create` 会将 `Driver`、`Internal`、`EnableIPv6` 以及第一个 `IPAM.Config` 条目中的 `Subnet`/`Gateway`/`IPRange` 映射到 `wslc network create` 的对应参数。IPv6 网络通常需要显式提供 IPv6 `Subnet`，因为 WSLC 可能没有可用的默认地址池。创建容器时只能加入一个额外网络：可通过 `HostConfig.NetworkMode`（仅网络名称）或 `NetworkingConfig.EndpointsConfig`（名称以及 `IPAMConfig.IPv4Address` 和 `Aliases`）指定，两者都会映射为 `container create` 的 `--network`/`--ip`/`--network-alias`。`POST /networks/{id}/connect` 和 `.../disconnect` 会先按 ID 或名称解析网络与容器，再映射到对应的 wslc 命令。

**事件。** `GET /events` 会转发 `wslc events --format json`。其输出已经采用 Docker 事件格式，每行一个 JSON 文档。`since` 和 `until` 会传递为 `--since` 和 `--until`，`filters` 会转换为重复的 `--filter key=value` 参数。

---

## 构建和测试

```pwsh
dotnet restore WslcDockerSocket.slnx
dotnet build WslcDockerSocket.slnx --configuration Release --no-restore
dotnet WslcDockerSocket.Tests/bin/Release/net10.0-windows/WslcDockerSocket.Tests.dll -noLogo -parallelMode none
```

测试套件包含三类测试：

- **单元和协议测试**：使用记录型伪对象覆盖端口解析、流帧处理、Registry 身份验证分类和 CLI 命令参数。不需要 WSLC。
- **HTTP 契约测试**：通过进程内管道运行真实应用，并断言 Docker 状态码和错误载荷。不需要 WSLC。
- **Testcontainers 测试**：通过进程内适配器启动真实 Redis、Kafka 和 RocketMQ 容器，需要正常工作的 WSLC 安装；首次运行时会拉取镜像。此类测试占约 70 秒总运行时间的大部分。

可使用 `-class` 单独运行一个测试类，例如：

```pwsh
dotnet WslcDockerSocket.Tests/bin/Release/net10.0-windows/WslcDockerSocket.Tests.dll -noLogo -parallelMode none -class WslcDockerSocket.Tests.DockerApiContractTest
```

测试会绑定命名管道。若测试运行被中断，可能有宿主进程仍占用管道，导致下一次运行报 `address already in use`。终止残留的测试宿主进程后重试。

---

## 安全与限制

- 本项目用于本地开发和实验。
- 适配器不执行身份验证。命名管道和 TCP 端口仅限运行适配器的账户使用；该账户的任何进程（包括能够访问 TCP 端口的容器）都可以完全控制 WSLC 容器。
- TCP 检查假设 WSLC 让容器连接运行在同一账户的进程中，这与本项目验证时所用机器上的情况一致。如果容器连接被拒绝，日志会说明原因；设为 `WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS=true` 可取消此检查。
- Docker API 有意只实现部分功能；详见上文的兼容性限制。
- 对于 WSLC 未提供的数据，客户端 UI 可能显示不完整。

---

## 许可证

MIT。

---

## 致谢

- 基于 [Microsoft WSL Containers](https://learn.microsoft.com/windows/wsl/containers/) 构建。
