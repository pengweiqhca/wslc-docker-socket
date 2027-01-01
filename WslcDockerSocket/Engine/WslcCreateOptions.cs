namespace WslcDockerSocket.Engine;

using System.Globalization;
using System.Text.Json;
using Api;
using Api.Contracts;

/// <summary>
/// Translates the settings of a Docker create request into <c>wslc container create</c> flags. A setting wslc cannot
/// express is rejected rather than dropped, which would report success for a container that runs differently.
/// </summary>
internal static class WslcCreateOptions
{
    /// <summary>HostConfig settings that change how a container runs and that wslc has no flag for.</summary>
    private static readonly string[] UnsupportedHostSettings =
    [
        "BlkioDeviceReadBps", "BlkioDeviceReadIOps", "BlkioDeviceWriteBps", "BlkioDeviceWriteIOps", "BlkioWeight",
        "BlkioWeightDevice", "CgroupParent", "CpuCount", "CpuPercent", "CpuPeriod", "CpuQuota", "CpuRealtimePeriod",
        "CpuRealtimeRuntime", "CpuShares", "CpusetCpus", "CpusetMems", "DeviceCgroupRules", "Devices", "ExtraHosts",
        "GroupAdd", "Init", "Links", "MemoryReservation", "MemorySwap", "OomKillDisable", "OomScoreAdj", "PidMode",
        "PidsLimit", "ReadonlyRootfs", "Runtime", "SecurityOpt", "StorageOpt", "Sysctls", "UTSMode", "UsernsMode",
        "VolumesFrom",
    ];

    public static void AddTo(List<string> command, DockerCreateContainerRequest request)
    {
        RejectUnsupported(request);
        if (!string.IsNullOrEmpty(request.WorkingDir))
        {
            // wslc refuses a relative path too, but as an unspecified failure instead of a bad request.
            if (!request.WorkingDir.StartsWith('/'))
            {
                throw Invalid($"The working directory '{request.WorkingDir}' is invalid, it needs to be an absolute path.");
            }

            command.AddRange(["--workdir", request.WorkingDir]);
        }

        AddValue(command, "--user", request.User);
        AddValue(command, "--domainname", request.Domainname);
        AddValue(command, "--stop-signal", request.StopSignal);
        if (request.StopTimeout is { } stopTimeout) command.AddRange(["--stop-timeout", Text(stopTimeout)]);
        if (request.OpenStdin) command.Add("--interactive");
        if (request.Tty) command.Add("--tty");
        AddHealthcheck(command, request.Healthcheck);

        if (request.HostConfig is not { } host) return;

        if (ReadRestartPolicy(host) is { } restartPolicy) command.AddRange(["--restart", restartPolicy]);
        foreach (var capability in host.CapAdd ?? []) command.AddRange(["--cap-add", capability]);
        foreach (var capability in host.CapDrop ?? []) command.AddRange(["--cap-drop", capability]);
        if (host.Memory > 0) command.AddRange(["--memory", Text(host.Memory)]);
        if (host.NanoCpus > 0)
        {
            command.AddRange(["--cpus", (host.NanoCpus / 1_000_000_000m).ToString(CultureInfo.InvariantCulture)]);
        }

        if (host.ShmSize > 0) command.AddRange(["--shm-size", Text(host.ShmSize)]);
        foreach (var limit in host.Ulimits ?? [])
        {
            command.AddRange(["--ulimit", $"{limit.Name}={Text(limit.Soft)}:{Text(limit.Hard)}"]);
        }

        foreach (var server in host.Dns ?? []) command.AddRange(["--dns", server]);
        foreach (var option in host.DnsOptions ?? []) command.AddRange(["--dns-option", option]);
        foreach (var domain in host.DnsSearch ?? []) command.AddRange(["--dns-search", domain]);
        if (host.PublishAllPorts) command.Add("--publish-all");
        AddDevices(command, host.DeviceRequests);
    }

    private static void RejectUnsupported(DockerCreateContainerRequest request)
    {
        if (request.NetworkDisabled) throw Unsupported("NetworkDisabled is not supported by the WSLC Docker socket.");
        if (request.Volumes is { Count: > 0 }) throw Unsupported("Volumes are not supported by the WSLC Docker socket yet.");
        if (request.HostConfig is not { } host) return;

        // Sharing another namespace is the only IPC mode that would be lost; the private modes are the default.
        if (host.IpcMode is { } ipc && (ipc == "host" || ipc.StartsWith("container:", StringComparison.Ordinal)))
        {
            throw Unsupported($"IPC mode '{ipc}' is not supported by the WSLC Docker socket.");
        }

        foreach (var (name, value) in host.OtherSettings ?? [])
        {
            if (UnsupportedHostSettings.Contains(name, StringComparer.OrdinalIgnoreCase) && IsSet(name, value))
            {
                throw Unsupported($"HostConfig.{name} is not supported by the WSLC Docker socket.");
            }
        }
    }

    private static bool IsSet(string name, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        // Docker's clients send 0, or -1 for "unlimited", for a numeric setting nobody asked for.
        JsonValueKind.Number => value.GetDouble() is not (0 or -1),
        // Some clients spell out the default runtime.
        JsonValueKind.String => value.GetString() is { Length: > 0 } text
            && !(name.Equals("Runtime", StringComparison.OrdinalIgnoreCase) && text == "runc"),
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => false,
    };

    /// <summary>Returns wslc's <c>--restart</c> value, or null when the container is not to be restarted.</summary>
    private static string? ReadRestartPolicy(DockerHostConfig host)
    {
        var name = host.RestartPolicy?.Name;
        var retries = host.RestartPolicy?.MaximumRetryCount ?? 0;
        if (retries < 0 || (retries > 0 && name != "on-failure"))
        {
            throw Invalid("A maximum retry count must be positive and is only valid with the 'on-failure' restart policy.");
        }

        if (name is null or "" or "no") return null;
        if (name is not ("always" or "unless-stopped" or "on-failure")) throw Invalid($"Invalid restart policy '{name}'.");
        if (host.AutoRemove) throw Invalid("AutoRemove cannot be combined with a restart policy.");
        return retries > 0 ? name + ":" + Text(retries) : name;
    }

    private static void AddHealthcheck(List<string> command, DockerHealthConfig? health)
    {
        if (health is null) return;
        if (health.StartInterval > 0)
        {
            throw Unsupported("Healthcheck.StartInterval is not supported by the WSLC Docker socket.");
        }

        switch (health.Test)
        {
            // Docker ignores the timing settings of a disabled health check.
            case ["NONE"]:
                command.Add("--no-healthcheck");
                return;
            // No test keeps the image's one and only overrides its timing.
            case null or []:
                break;
            case ["CMD-SHELL", var script]:
                command.AddRange(["--health-cmd", script]);
                break;
            // wslc only takes a shell command, so each argument is quoted to reach the program unchanged.
            case ["CMD", _, ..]:
                command.AddRange(["--health-cmd", string.Join(' ', health.Test.Skip(1).Select(ShellQuote))]);
                break;
            default:
                throw Invalid("A health check test must be NONE, CMD-SHELL with one command, or CMD with arguments.");
        }

        AddDuration(command, "--health-interval", health.Interval);
        AddDuration(command, "--health-timeout", health.Timeout);
        AddDuration(command, "--health-start-period", health.StartPeriod);
        if (health.Retries > 0) command.AddRange(["--health-retries", Text(health.Retries)]);
    }

    private static string ShellQuote(string argument) => "'" + argument.Replace("'", "'\\''") + "'";

    private static void AddDevices(List<string> command, List<DockerDeviceRequest>? requests)
    {
        if (requests is not { Count: > 0 }) return;
        if (requests is not [{ Driver: null or "", Count: -1, DeviceIDs: null or [], Capabilities: [["gpu"]] }])
        {
            throw Unsupported("The only device request the WSLC Docker socket supports is all GPUs (--gpus all).");
        }

        command.AddRange(["--gpus", "all"]);
    }

    private static void AddDuration(List<string> command, string flag, long nanoseconds)
    {
        if (nanoseconds > 0) command.AddRange([flag, Text(nanoseconds) + "ns"]);
    }

    private static void AddValue(List<string> command, string flag, string? value)
    {
        if (!string.IsNullOrEmpty(value)) command.AddRange([flag, value]);
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static DockerApiException Unsupported(string message) => new(StatusCodes.Status501NotImplemented, message);

    private static DockerApiException Invalid(string message) => new(StatusCodes.Status400BadRequest, message);
}
