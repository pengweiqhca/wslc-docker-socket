using System.Security.Principal;

namespace WslcDockerSocket.Hosting;


internal sealed class DockerSocketOptions
{
    /// <summary>
    /// The WSLC session every command runs in. Unless configured, it is pinned only for an elevated process, to the session name wslc derives for the account, so that an elevated adapter does not get the separate <c>wslc-cli-admin-*</c> session wslc picks for an elevated token. Set it empty to let wslc choose the session for the current process.
    /// </summary>
    public string? Session { get; init; }

    public required ushort TcpPort { get; init; }

    public required string NamedPipe { get; init; }

    public required bool DisableNamedPipe { get; init; }

    public required bool EnableTcp { get; init; }

    /// <summary>
    /// Whether containers are kept from reaching this engine. Otherwise it listens on the loopback address, which
    /// containers reach as <see cref="ContainerHost"/>.
    /// </summary>
    public required bool DisableContainerAccess { get; init; }

    /// <summary>The name under which containers reach the loopback address of this machine.</summary>
    public required string ContainerHost { get; init; }

    /// <summary>Whether other accounts on this machine may use the engine.</summary>
    public required bool AllowLocalUsers { get; init; }

    public static DockerSocketOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var namedPipe = configuration["WSLC_DOCKER_SOCKET_PIPE_NAME"] ?? "docker_engine";
        if (string.IsNullOrWhiteSpace(namedPipe))
        {
            throw new InvalidOperationException("WSLC_DOCKER_SOCKET_PIPE_NAME cannot be empty.");
        }

        var disableNamedPipe = configuration.GetValue<bool?>("WSLC_DOCKER_SOCKET_DISABLE_NAMED_PIPE") ?? false;
        var enableTcp = configuration.GetValue<bool?>("WSLC_DOCKER_SOCKET_ENABLE_TCP") ?? false;
        // The second name is the one released versions used.
        var disableContainerAccess = configuration.GetValue<bool?>("WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS")
                                     ?? configuration.GetValue<bool?>("WSLC_DOCKER_SOCKET_DISABLE_HYPERV_TCP") ?? false;
        var containerHost = configuration["WSLC_DOCKER_SOCKET_CONTAINER_HOST"];
        if (disableNamedPipe && !enableTcp && disableContainerAccess)
        {
            throw new InvalidOperationException(
                "At least one listener must be enabled. Enable the named pipe, set WSLC_DOCKER_SOCKET_ENABLE_TCP=true, or allow container access.");
        }

        return new DockerSocketOptions
        {
            NamedPipe = namedPipe,
            DisableNamedPipe = disableNamedPipe,
            TcpPort = configuration.GetValue<ushort?>("WSLC_DOCKER_SOCKET_TCP_PORT") ?? 2375,
            EnableTcp = enableTcp,
            DisableContainerAccess = disableContainerAccess,
            ContainerHost = string.IsNullOrWhiteSpace(containerHost) ? "host.wslc.internal" : containerHost,
            AllowLocalUsers = configuration.GetValue<bool?>("WSLC_DOCKER_SOCKET_ALLOW_LOCAL_USERS") ?? false,
            Session = configuration["WSLC_DOCKER_SOCKET_SESSION"]
                      ?? (IsAdministrator() ? $"wslc-cli-{Environment.UserName}" : null),
        };
    }

    /// <summary>
    /// 判断当前进程是否以管理员身份运行
    /// </summary>
    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();

        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
