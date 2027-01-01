namespace WslcDockerSocket.Api.Contracts;

using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class DockerCreateContainerRequest
{
    public string? Hostname { get; set; }

    public string? Image { get; set; }

    public string[]? Cmd { get; set; }

    public string[]? Entrypoint { get; set; }

    public string[]? Env { get; set; }

    public string? WorkingDir { get; set; }

    public bool Tty { get; set; }

    public Dictionary<string, string>? Labels { get; set; }

    public Dictionary<string, object>? ExposedPorts { get; set; }

    public string? User { get; set; }

    public string? Domainname { get; set; }

    public string? StopSignal { get; set; }

    public int? StopTimeout { get; set; }

    public bool OpenStdin { get; set; }

    public bool NetworkDisabled { get; set; }

    public Dictionary<string, object>? Volumes { get; set; }

    public DockerHealthConfig? Healthcheck { get; set; }

    public DockerHostConfig? HostConfig { get; set; }

    public DockerNetworkingConfig? NetworkingConfig { get; set; }
}

internal sealed class DockerHostConfig
{
    public bool AutoRemove { get; set; }

    public bool Privileged { get; set; }

    public string? NetworkMode { get; set; }

    public Dictionary<string, List<DockerHostPortBinding>?>? PortBindings { get; set; }

    public string[]? Binds { get; set; }

    public List<object>? Mounts { get; set; }

    public Dictionary<string, string>? Tmpfs { get; set; }

    public long Memory { get; set; }

    public string[]? CapAdd { get; set; }

    public string[]? CapDrop { get; set; }

    public DockerRestartPolicy? RestartPolicy { get; set; }

    public long NanoCpus { get; set; }

    public long ShmSize { get; set; }

    public List<DockerUlimit>? Ulimits { get; set; }

    public string[]? Dns { get; set; }

    public string[]? DnsOptions { get; set; }

    public string[]? DnsSearch { get; set; }

    public bool PublishAllPorts { get; set; }

    public List<DockerDeviceRequest>? DeviceRequests { get; set; }

    public string? IpcMode { get; set; }

    /// <summary>Every setting without a property above, kept so that unsupported ones can be rejected.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherSettings { get; set; }
}

internal sealed class DockerHealthConfig
{
    public string[]? Test { get; set; }

    /// <summary>Durations are in nanoseconds; zero keeps the image's value.</summary>
    public long Interval { get; set; }

    public long Timeout { get; set; }

    public long StartPeriod { get; set; }

    public long StartInterval { get; set; }

    public int Retries { get; set; }
}

internal sealed class DockerUlimit
{
    public string? Name { get; set; }

    public long Soft { get; set; }

    public long Hard { get; set; }
}

internal sealed class DockerDeviceRequest
{
    public string? Driver { get; set; }

    public int Count { get; set; }

    public string[]? DeviceIDs { get; set; }

    public string[][]? Capabilities { get; set; }
}

internal sealed class DockerRestartPolicy
{
    public string? Name { get; set; }

    public int MaximumRetryCount { get; set; }
}

internal sealed class DockerHostPortBinding
{
    public string? HostIp { get; set; }

    public string? HostPort { get; set; }
}

internal sealed class DockerNetworkingConfig
{
    public Dictionary<string, object>? EndpointsConfig { get; set; }
}

internal sealed class DockerCreateNetworkRequest
{
    public string? Name { get; set; }

    public string? Driver { get; set; }

    public bool Internal { get; set; }

    public bool Attachable { get; set; }

    public bool EnableIPv6 { get; set; }

    public DockerNetworkIpam? IPAM { get; set; }

    public Dictionary<string, string>? Options { get; set; }

    public Dictionary<string, string>? Labels { get; set; }
}

internal sealed class DockerNetworkIpam
{
    public string? Driver { get; set; }

    public List<DockerNetworkIpamConfig>? Config { get; set; }
}

internal sealed class DockerNetworkIpamConfig
{
    public string? Subnet { get; set; }

    public string? Gateway { get; set; }

    public string? IPRange { get; set; }
}

internal sealed class DockerNetworkConnectRequest
{
    public string? Container { get; set; }

    public DockerNetworkEndpointConfig? EndpointConfig { get; set; }
}

internal sealed class DockerNetworkEndpointConfig
{
    public string[]? Aliases { get; set; }

    public string[]? Links { get; set; }

    public DockerNetworkEndpointIpamConfig? IPAMConfig { get; set; }
}

internal sealed class DockerNetworkEndpointIpamConfig
{
    public string? IPv4Address { get; set; }

    public string? IPv6Address { get; set; }
}

internal sealed class DockerNetworkDisconnectRequest
{
    public string? Container { get; set; }

    public bool Force { get; set; }
}

internal sealed class DockerExecCreateRequest
{
    public string[]? Cmd { get; set; }

    public string[]? Env { get; set; }

    public string? WorkingDir { get; set; }

    public string? User { get; set; }

    public bool Tty { get; set; }

    public bool AttachStdin { get; set; }

    public bool AttachStdout { get; set; }

    public bool AttachStderr { get; set; }

    public string? DetachKeys { get; set; }

    /// <summary>Terminal height and width.</summary>
    public int[]? ConsoleSize { get; set; }

    public bool Privileged { get; set; }
}

internal sealed class DockerExecStartRequest
{
    public bool Detach { get; set; }

    public bool Tty { get; set; }

    /// <summary>Terminal height and width.</summary>
    public int[]? ConsoleSize { get; set; }
}
