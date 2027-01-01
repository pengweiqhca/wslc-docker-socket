using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WslcDockerSocket.Api;
using WslcDockerSocket.Api.Contracts;
using WslcDockerSocket.Hosting;

namespace WslcDockerSocket.Engine;

internal sealed class WslcDockerEngine : IDisposable
{
    private const string ImageNotFound = "WSLC_E_IMAGE_NOT_FOUND";
    private static readonly string[] AttachParameterNames = ["detachKeys", "logs", "stderr", "stdin", "stdout", "stream"];
    private static readonly string[] LogParameterNames =
        ["details", "follow", "since", "stderr", "stdout", "tail", "timestamps", "until"];
    private static readonly JsonElement EmptyJsonObject = JsonDocument.Parse("{}").RootElement.Clone();
    private readonly IWslcCommandRunner _commandRunner;
    private readonly WslcCliContainerCatalog _containerCatalog;
    private readonly WslcCliImageCatalog _imageCatalog;
    private readonly WslcCliResourceCatalog _resourceCatalog;
    private readonly WslRuntimeDiagnosticsProvider _runtimeDiagnostics;
    private readonly Uri? _dockerSocketMountDockerHost;
    private readonly WslcEngineClient _engineClient;
    // Fixed for a container's lifetime, so read once; keyed by short id. Holds nothing that a restart would lose.
    private readonly ConcurrentDictionary<string, ContainerStreams> _containerStreams = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public WslcDockerEngine(DockerSocketMountAdvertisement? mountAdvertisement = null)
        : this(new WslcCommandRunner(), new WslRuntimeDiagnosticsProvider(), mountAdvertisement)
    {
    }

    internal WslcDockerEngine(IWslcCommandRunner commandRunner, WslRuntimeDiagnosticsProvider runtimeDiagnostics,
        DockerSocketMountAdvertisement? mountAdvertisement = null)
    {
        _commandRunner = commandRunner;
        _containerCatalog = new WslcCliContainerCatalog(commandRunner);
        _imageCatalog = new WslcCliImageCatalog(commandRunner);
        _resourceCatalog = new WslcCliResourceCatalog(commandRunner);
        _engineClient = new WslcEngineClient(commandRunner);
        _runtimeDiagnostics = runtimeDiagnostics;
        _dockerSocketMountDockerHost = (mountAdvertisement ?? DockerSocketMountAdvertisement.None).DockerHost;
    }

    public static object GetVersion() => new
    {
        Version = typeof(WslcDockerEngine).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        ApiVersion = "1.43",
        MinAPIVersion = "1.24",
        Os = "linux",
        Arch = DockerArchitecture.ToVersionArchitecture(RuntimeInformation.ProcessArchitecture),
        Experimental = false,
    };

    public async Task<object> GetInfoAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        var diagnosticsTask = _runtimeDiagnostics.GetAsync();
        var containersTask = _containerCatalog.ListAsync(ct);
        var imagesTask = _imageCatalog.CountAsync(ct);
        await Task.WhenAll(diagnosticsTask, containersTask, imagesTask).ConfigureAwait(false);
        var containers = await containersTask.ConfigureAwait(false);
        var diagnostics = await diagnosticsTask.ConfigureAwait(false);
        return new
        {
            ID = Environment.MachineName,
            Containers = containers.Count,
            ContainersRunning = containers.Count(container => container.DockerState == "running"),
            ContainersPaused = 0,
            ContainersStopped = containers.Count(container => container.DockerState == "exited"),
            Images = await imagesTask.ConfigureAwait(false),
            Driver = "wslc",
            OSType = "linux",
            Architecture = DockerArchitecture.ToInfoArchitecture(RuntimeInformation.ProcessArchitecture),
            NCPU = Environment.ProcessorCount,
            diagnostics.MemTotal,
            diagnostics.KernelVersion,
            diagnostics.OperatingSystem,
            Name = Environment.MachineName,
            diagnostics.ServerVersion,
        };
    }

    public async Task<IReadOnlyList<JsonElement>> ListImagesAsync(IQueryCollection query, CancellationToken ct)
    {
        var filters = DockerFilters.FromQuery(query, "label", "reference", "dangling");
        var images = await _imageCatalog.ListAsync(ct).ConfigureAwait(false);
        return filters.IsEmpty ? images : [.. images.Where(image => MatchesImage(image, filters))];
    }

    private static bool MatchesImage(JsonElement image, DockerFilters filters)
    {
        var tags = image.TryGetProperty("RepoTags", out var repoTags) && repoTags.ValueKind == JsonValueKind.Array
            ? repoTags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String)
                .Select(tag => tag.GetString() ?? string.Empty).ToArray()
            : [];
        // Docker treats an image with no repository tag as dangling.
        if (!filters.MatchesBoolean("dangling", tags.Length == 0)) return false;
        if (!filters.MatchesLabels(image.TryGetProperty("Labels", out var labels) ? labels : default)) return false;
        var references = filters.Values("reference");
        return references.Count == 0
               || references.Any(reference => tags.Any(tag => DockerImageReference.Parse(reference).Matches(tag)));
    }

    public Task<JsonElement> InspectImageAsync(string image, CancellationToken ct) => _imageCatalog.InspectAsync(image, ct);

    public Task PullImageAsync(DockerImageReference image, string registryAuth,
        Func<DockerPullProgress, CancellationToken, ValueTask> writeProgressAsync, CancellationToken ct)
    {
        ThrowIfDisposed();
        return ClassifyRegistryAuth(registryAuth) switch
        {
            RegistryAuthKind.Malformed => throw new DockerApiException(StatusCodes.Status400BadRequest, "X-Registry-Auth is invalid."),
            RegistryAuthKind.Credentialed => throw new DockerApiException(StatusCodes.Status501NotImplemented,
                                "Registry authentication is not supported by the WSLC Docker socket."),
            _ => _imageCatalog.PullAsync(image.CanonicalName, writeProgressAsync, ct),
        };
    }

    public async Task<string> CreateContainerAsync(string requestedName, DockerCreateContainerRequest request, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Image))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Image is required");
        }

        RejectUnsupportedConfiguration(request, _dockerSocketMountDockerHost);
        var image = DockerImageReference.Parse(request.Image);
        var command = BuildCreateCommand(requestedName, request, image.CanonicalName, _dockerSocketMountDockerHost);
        var result = await _commandRunner.RunAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            // Docker answers 404 for a missing image, on which its CLI pulls, showing progress, and tries again.
            if (result.StandardError.Contains(ImageNotFound, StringComparison.Ordinal)
                || result.StandardOutput.Contains(ImageNotFound, StringComparison.Ordinal))
            {
                throw new DockerApiException(StatusCodes.Status404NotFound, $"No such image: {request.Image}");
            }

            ThrowMutationFailure(command, result, requestedName);
        }

        var identifier = ReadCreatedContainerId(result.StandardOutput);
        var reconciliationKey = !string.IsNullOrWhiteSpace(identifier) ? identifier : requestedName;
        if (string.IsNullOrWhiteSpace(reconciliationKey))
        {
            throw new DockerApiException(StatusCodes.Status500InternalServerError,
                "WSLC created a container but did not return an identifier.");
        }

        var id = (await _containerCatalog.ResolveAsync(reconciliationKey, ct).ConfigureAwait(false)).Id;
        _containerStreams[ShortId(id)] = new(request.Tty, request.OpenStdin);
        return id;
    }

    public async Task<bool> StartContainerAsync(string id, CancellationToken ct)
    {
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        if (container.DockerState == "running")
        {
            return false;
        }

        // Nothing is looked up afterwards: a short-lived container with --rm may already be gone.
        await RunMutationAsync(["container", "start", container.Id], ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> StopContainerAsync(string id, CancellationToken ct)
    {
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        if (container.DockerState != "running")
        {
            return false;
        }

        await RunMutationAsync(["container", "stop", container.Id], ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Unlike start/stop, restart has no running-state short circuit: Docker's restart always runs the stop
    /// (if running) and start sequence regardless of current state, and so does <c>wslc container restart</c>.
    /// </summary>
    public async Task RestartContainerAsync(string id, int? timeoutSeconds, CancellationToken ct)
    {
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        var command = new List<string> { "container", "restart" };
        if (timeoutSeconds is { } seconds)
        {
            command.AddRange(["--timeout", seconds.ToString(CultureInfo.InvariantCulture)]);
        }

        command.Add(container.Id);
        await RunMutationAsync(command, ct).ConfigureAwait(false);
    }

    public async Task CopyArchiveToContainerAsync(string id, string path, bool noOverwriteDirNonDir, bool copyUidGid,
        Stream archive, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(archive);
        ValidateArchiveDestinationPath(path);
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        await _engineClient.UploadArchiveAsync(container.Id, path, noOverwriteDirNonDir, copyUidGid, archive, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Describes a path in the container, which Docker's CLI asks for before it copies something there.</summary>
    public async Task<string> StatArchiveAsync(string id, string path, CancellationToken ct)
    {
        ThrowIfDisposed();
        ValidateArchiveDestinationPath(path);
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        return await _engineClient.StatArchiveAsync(container.Id, path, ct).ConfigureAwait(false);
    }

    public async Task WaitForContainerAsync(string id, string? condition, HttpResponse response, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (condition is not (null or "" or "not-running" or "next-exit" or "removed"))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, $"Invalid wait condition '{condition}'.");
        }

        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        using var wait = await _engineClient.WaitContainerAsync(container.Id, condition, ct).ConfigureAwait(false);
        // `docker run` asks to wait before it starts the container, and starts it only once these headers arrive.
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
        var result = await wait.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await result.CopyToAsync(response.Body, ct).ConfigureAwait(false);
    }

    public async Task KillContainerAsync(string id, string? signal, CancellationToken ct)
    {
        ThrowIfDisposed();
        // A value starting with '-' would be read as another option.
        if (!string.IsNullOrEmpty(signal)
            && (signal[0] == '-' || !signal.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-')))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, $"Invalid signal: {signal}");
        }

        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        if (container.DockerState != "running")
        {
            throw new DockerApiException(StatusCodes.Status409Conflict, $"Container {container.Id} is not running");
        }

        string[] options = string.IsNullOrEmpty(signal) ? [] : ["--signal", signal];
        string[] command = ["container", "kill", .. options, container.Id];
        var result = await _commandRunner.RunAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode == 0) return;
        if (result.StandardError.Contains("Invalid signal value", StringComparison.Ordinal))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, $"Invalid signal: {signal}");
        }

        ThrowMutationFailure(command, result, null);
    }

    public async Task ResizeContainerAsync(string id, int height, int width, CancellationToken ct)
    {
        ThrowIfDisposed();
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        await _engineClient.ResizeContainerAsync(container.Id, height, width, ct).ConfigureAwait(false);
    }

    public async Task<EngineAttachment> AttachContainerAsync(string id, IQueryCollection query, CancellationToken ct)
    {
        ThrowIfDisposed();
        var stdin = DockerQuery.ReadBoolean(query, "stdin", false);
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        var streams = await GetContainerStreamsAsync(container.Id, ct).ConfigureAwait(false);
        var forwarded = QueryString.Create(query.Where(parameter => AttachParameterNames.Contains(parameter.Key)));
        var attachment = await _engineClient.AttachContainerAsync(container.Id, forwarded, ct).ConfigureAwait(false);
        return attachment with { OpenStdin = stdin && streams.OpenStdin, Tty = streams.Tty };
    }

    /// <summary>Whether a container has a terminal and an input, which wslc's inspect does not report.</summary>
    private async Task<ContainerStreams> GetContainerStreamsAsync(string containerId, CancellationToken ct)
    {
        if (_containerStreams.TryGetValue(ShortId(containerId), out var known)) return known;
        var inspect = await _engineClient.InspectContainerAsync(containerId, ct).ConfigureAwait(false);
        var config = inspect.GetProperty("Config");
        var streams = new ContainerStreams(config.GetProperty("Tty").GetBoolean(),
            config.GetProperty("OpenStdin").GetBoolean());
        _containerStreams[ShortId(containerId)] = streams;
        return streams;
    }

    /// <summary>Like <see cref="GetContainerStreamsAsync"/>, for requests that must work without the engine.</summary>
    private async Task<ContainerStreams?> TryGetContainerStreamsAsync(string containerId, CancellationToken ct)
    {
        try
        {
            return await GetContainerStreamsAsync(containerId, ct).ConfigureAwait(false);
        }
        catch (DockerApiException)
        {
            return null;
        }
    }

    private static string ShortId(string containerId) => containerId.Length > 12 ? containerId[..12] : containerId;

    private readonly record struct ContainerStreams(bool Tty, bool OpenStdin);

    public async Task DeleteContainerAsync(string id, bool force, bool removeVolumes, CancellationToken ct)
    {
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        var command = new List<string> { "container", "remove" };
        if (force)
        {
            command.Add("--force");
        }

        // Only anonymous volumes go with the container, which is also what Docker's "v" parameter means.
        if (removeVolumes)
        {
            command.Add("--volumes");
        }

        command.Add(container.Id);
        await RunMutationAsync(command, ct).ConfigureAwait(false);
        _containerStreams.TryRemove(ShortId(container.Id), out _);
    }

    public async Task<JsonElement> InspectContainerAsync(string id, CancellationToken ct)
    {
        var inspect = await _containerCatalog.InspectAsync(id, ct).ConfigureAwait(false);
        // Docker's CLI reads these to decide how to attach and how to print logs.
        if (await TryGetContainerStreamsAsync(ReadString(inspect, "Id")!, ct).ConfigureAwait(false) is not { } streams
            || JsonObject.Create(inspect) is not { } node || node["Config"] is not JsonObject config)
        {
            return inspect;
        }

        config["Tty"] = streams.Tty;
        config["OpenStdin"] = streams.OpenStdin;
        return JsonSerializer.SerializeToElement(node);
    }

    public async Task<HttpResponseMessage> DownloadArchiveAsync(string id, string path, CancellationToken ct)
    {
        ThrowIfDisposed();
        ValidateArchiveDestinationPath(path);
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        return await _engineClient.DownloadArchiveAsync(container.Id, path, ct).ConfigureAwait(false);
    }

    public async Task<object> ListVolumesAsync(IQueryCollection query, CancellationToken ct) => new
    {
        Volumes = Filter(await _resourceCatalog.ListAndInspectAsync("volume", ct).ConfigureAwait(false),
            DockerFilters.FromQuery(query, "label", "name", "driver")),
        Warnings = Array.Empty<string>(),
    };

    private static IReadOnlyList<JsonElement> Filter(IReadOnlyList<JsonElement> resources, DockerFilters filters)
    {
        if (filters.IsEmpty) return resources;
        return
        [
            .. resources.Where(resource =>
                filters.MatchesLabels(resource.TryGetProperty("Labels", out var labels) ? labels : default)
                && filters.MatchesSubstring("name", ReadResourceString(resource, "Name"))
                && filters.MatchesExact("driver", ReadResourceString(resource, "Driver"))
                && filters.MatchesIdPrefix("id", ReadResourceString(resource, "Id"))),
        ];
    }

    private static string? ReadResourceString(JsonElement resource, string name) =>
        resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public Task<JsonElement> InspectVolumeAsync(string name, CancellationToken ct) => _resourceCatalog.InspectAsync("volume", name, ct);

    public Task DeleteVolumeAsync(string name, CancellationToken ct)
    {
        ThrowIfDisposed();
        return _resourceCatalog.RemoveAsync("volume", name, ct);
    }

    public Task DeleteNetworkAsync(string idOrName, CancellationToken ct)
    {
        ThrowIfDisposed();
        return _resourceCatalog.RemoveAsync("network", idOrName, ct);
    }

    public Task<IReadOnlyList<object>> DeleteImageAsync(string image, bool force, bool noPrune, CancellationToken ct)
    {
        ThrowIfDisposed();
        return _imageCatalog.RemoveAsync(image, force, noPrune, ct);
    }
    public async Task<IReadOnlyList<JsonElement>> ListNetworksAsync(IQueryCollection query, CancellationToken ct) =>
        Filter(await _resourceCatalog.ListAndInspectAsync("network", ct).ConfigureAwait(false),
            DockerFilters.FromQuery(query, "label", "name", "driver", "id"));
    public Task<JsonElement> InspectNetworkAsync(string idOrName, CancellationToken ct) => _resourceCatalog.InspectAsync("network", idOrName, ct);

    public async Task<(string Id, string Warning)> CreateNetworkAsync(DockerCreateNetworkRequest request, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Name is required");
        }

        if (request.Attachable) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Attachable networks are not supported by the WSLC Docker socket yet.");
        if (request.IPAM?.Config is { Count: > 1 }) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Multiple IPAM configs per network are not supported by the WSLC Docker socket yet.");

        var command = new List<string> { "network", "create" };
        if (!string.IsNullOrWhiteSpace(request.Driver)) command.AddRange(["--driver", request.Driver]);
        if (request.Internal) command.Add("--internal");
        if (request.EnableIPv6) command.Add("--ipv6");
        var ipamConfig = request.IPAM?.Config?.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(ipamConfig?.Subnet)) command.AddRange(["--subnet", ipamConfig.Subnet]);
        if (!string.IsNullOrWhiteSpace(ipamConfig?.Gateway)) command.AddRange(["--gateway", ipamConfig.Gateway]);
        if (!string.IsNullOrWhiteSpace(ipamConfig?.IPRange)) command.AddRange(["--ip-range", ipamConfig.IPRange]);
        foreach (var (key, value) in request.Options ?? []) command.AddRange(["--opt", $"{key}={value}"]);
        foreach (var (key, value) in request.Labels ?? []) command.AddRange(["--label", $"{key}={value}"]);
        command.Add(request.Name);

        var result = await _commandRunner.RunAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            ThrowMutationFailure(command, result, request.Name);
        }

        var network = await _resourceCatalog.InspectAsync("network", request.Name, ct).ConfigureAwait(false);
        var id = network.TryGetProperty("Id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String
            ? idProperty.GetString() ?? request.Name
            : request.Name;
        return (id, string.Empty);
    }

    public async Task ConnectNetworkAsync(string networkId, DockerNetworkConnectRequest request, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Container))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Container is required");
        }

        if (request.EndpointConfig?.IPAMConfig?.IPv6Address is { Length: > 0 }) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Assigning an IPv6 address on connect is not supported by the WSLC Docker socket yet.");

        var network = await _resourceCatalog.InspectAsync("network", networkId, ct).ConfigureAwait(false);
        var networkName = ReadString(network, "Name") is { Length: > 0 } name ? name : networkId;
        var container = await _containerCatalog.ResolveAsync(request.Container, ct).ConfigureAwait(false);

        var command = new List<string> { "network", "connect" };
        if (!string.IsNullOrWhiteSpace(request.EndpointConfig?.IPAMConfig?.IPv4Address)) command.AddRange(["--ip", request.EndpointConfig.IPAMConfig.IPv4Address]);
        foreach (var alias in request.EndpointConfig?.Aliases ?? []) command.AddRange(["--network-alias", alias]);
        foreach (var link in request.EndpointConfig?.Links ?? []) command.AddRange(["--link", link]);
        command.AddRange([networkName, container.Id]);

        await RunMutationAsync(command, ct).ConfigureAwait(false);
    }

    public async Task DisconnectNetworkAsync(string networkId, DockerNetworkDisconnectRequest request, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Container))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Container is required");
        }

        var network = await _resourceCatalog.InspectAsync("network", networkId, ct).ConfigureAwait(false);
        var networkName = ReadString(network, "Name") is { Length: > 0 } name ? name : networkId;
        // Docker's Force flag skips validation that is only meaningful when disconnecting a container the
        // network driver itself cannot reach; wslc has no equivalent switch, and the plain disconnect command
        // has the same effect either way.
        var container = await _containerCatalog.ResolveAsync(request.Container, ct).ConfigureAwait(false);

        await RunMutationAsync(["network", "disconnect", networkName, container.Id], ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<object>> ListContainersAsync(IQueryCollection query, CancellationToken ct)
    {
        var includeStopped = string.Equals(query["all"], "1", StringComparison.Ordinal)
                             || string.Equals(query["all"], "true", StringComparison.OrdinalIgnoreCase);
        var filters = DockerFilters.FromQuery(query, "label", "id", "name", "status");
        var containers = await _containerCatalog.ListAsync(ct).ConfigureAwait(false);
        var visible = containers
            .Where(container => includeStopped || container.DockerState == "running")
            .Where(container => filters.MatchesIdPrefix("id", container.Id)
                                && filters.MatchesSubstring("name", container.Name)
                                && filters.MatchesExact("status", container.DockerState))
            .ToList();
        var inspected = await _containerCatalog.InspectManyAsync([.. visible.Select(container => container.Id)], ct)
            .ConfigureAwait(false);
        // Compose recreates a container whose listed networks do not carry the ids of the networks it expects.
        var networkIds = inspected.Values.Any(detail => ToListNetworks(detail).EnumerateObject().Any())
            ? await _resourceCatalog.ReadNetworkIdsAsync(ct).ConfigureAwait(false)
            : new Dictionary<string, string>();
        // Labels are only available from inspect, so label filters are applied after the details are read.
        return
        [
            .. visible.Select(container => (Container: container, Detail: Detail(container, inspected)))
                .Where(entry => filters.MatchesLabels(ToListLabels(entry.Detail)))
                .Select(entry => ToListResponse(entry.Container, inspected, networkIds)),
        ];
    }

    public Task RecoverContainerNamesAsync(CancellationToken ct) => _containerCatalog.RecoverNamesAsync(ct);

    public async Task RenameContainerAsync(string id, string name, CancellationToken ct)
    {
        ThrowIfDisposed();
        var newName = name.TrimStart('/');
        if (newName.Length == 0)
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "A new name is required.");
        }

        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        // wslc has no rename. Its own commands resolve the new name afterwards, but its listing keeps the old one.
        await _engineClient.RenameContainerAsync(container.Id, newName, ct).ConfigureAwait(false);
        _containerCatalog.Renamed(container.Id, newName);
    }

    public async Task<string> CreateExecAsync(string containerId, DockerExecCreateRequest request, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (request.Cmd is not { Length: > 0 })
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Exec command is required");
        }

        // A privileged exec would hand the client the capabilities of the session's virtual machine.
        if (request.Privileged)
        {
            throw new DockerApiException(StatusCodes.Status501NotImplemented,
                "Privileged execs are not supported by the WSLC Docker socket yet.");
        }

        // Resolving first keeps execs to containers WSLC knows, and brings up the session the engine lives in.
        var container = await _containerCatalog.ResolveAsync(containerId, ct).ConfigureAwait(false);
        return await _engineClient.CreateExecAsync(container.Id, request, ct).ConfigureAwait(false);
    }

    public Task<JsonElement> InspectExecAsync(string id, CancellationToken ct) =>
        _engineClient.InspectExecAsync(RequireExecId(id), ct);

    public Task ResizeExecAsync(string id, int height, int width, CancellationToken ct) =>
        _engineClient.ResizeExecAsync(RequireExecId(id), height, width, ct);

    public Task<HttpResponseMessage> StartExecAsync(string id, DockerExecStartRequest request, CancellationToken ct) =>
        _engineClient.StartExecAsync(RequireExecId(id), request, ct);

    public async Task<EngineAttachment> AttachExecAsync(string id, DockerExecStartRequest request, CancellationToken ct)
    {
        var exec = await _engineClient.InspectExecAsync(RequireExecId(id), ct).ConfigureAwait(false);
        var openStdin = exec.TryGetProperty("OpenStdin", out var value) && value.ValueKind == JsonValueKind.True;
        var attachment = await _engineClient.AttachExecAsync(id, request, ct).ConfigureAwait(false);
        return attachment with { OpenStdin = openStdin, Tty = request.Tty };
    }

    /// <summary>
    /// An exec id goes into the path of an engine request, so nothing but the engine's own id shape may pass: a
    /// crafted one could otherwise reach any endpoint of the engine.
    /// </summary>
    private string RequireExecId(string id)
    {
        ThrowIfDisposed();
        return id.Length == 64 && id.All(char.IsAsciiHexDigitLower)
            ? id
            : throw new DockerApiException(StatusCodes.Status404NotFound, $"No such exec instance: {id}");
    }

    private static void AddEnvironment(List<string> command, string variable)
    {
        // Never pass a bare name on: wslc would fill in the value from the environment of this process.
        DockerEnvironment.Parse([variable]);
        command.AddRange(["--env", variable]);
    }

    public async Task<HttpResponseMessage> GetLogsAsync(string id, IQueryCollection query, CancellationToken ct)
    {
        ThrowIfDisposed();
        var container = await _containerCatalog.ResolveAsync(id, ct).ConfigureAwait(false);
        var forwarded = QueryString.Create(query.Where(parameter => LogParameterNames.Contains(parameter.Key)));
        return await _engineClient.LogsAsync(container.Id, forwarded, ct).ConfigureAwait(false);
    }

    private static readonly string[] SupportedEventFilterNames =
        ["container", "event", "image", "label", "network", "type", "volume"];

    /// <summary>Forwards <c>wslc events</c>, one Docker event JSON document per call.</summary>
    public async Task StreamEventsAsync(IQueryCollection query, Func<string, CancellationToken, ValueTask> writeEventAsync, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(writeEventAsync);
        // Validated and the command built before any streaming starts: throwing here, before the first await,
        // surfaces as a normal exception out of this async method rather than mid-stream, so the HTTP handler's
        // response hasn't started yet and the exception middleware can still set the correct status code.
        var command = BuildEventsCommand(query);

        await _commandRunner.StreamLinesAsync(command, async (line, cancellationToken) =>
        {
            // wslc's JSON is already Docker's event shape; anything else, such as a warning, is not an event.
            if (line.StartsWith('{'))
            {
                await writeEventAsync(line, cancellationToken).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private static List<string> BuildEventsCommand(IQueryCollection query)
    {
        var filters = DockerFilters.FromQuery(query, SupportedEventFilterNames);
        var command = new List<string> { "events", "--format", "json" };
        foreach (var bound in (string[])["since", "until"])
        {
            var value = query[bound].ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                command.AddRange([$"--{bound}", value]);
            }
        }

        foreach (var name in SupportedEventFilterNames)
        {
            foreach (var value in filters.Values(name))
            {
                command.AddRange(["--filter", $"{name}={value}"]);
            }
        }

        return command;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _engineClient.Dispose();
        }
    }

    private static List<string> BuildCreateCommand(string requestedName, DockerCreateContainerRequest request, string image, Uri? dockerSocketMountDockerHost)
    {
        // Docker never pulls on create; wslc would by default, silently.
        var command = new List<string> { "container", "create", "--pull", "never" };
        if (request.HostConfig?.AutoRemove == true) command.Add("--rm");
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            command.AddRange(["--name", requestedName]);
        }

        if (!string.IsNullOrWhiteSpace(request.Hostname)) command.AddRange(["--hostname", request.Hostname]);
        foreach (var variable in request.Env ?? []) AddEnvironment(command, variable);

        // A sole Docker-socket bind mount cannot be backed by a real file; the container gets network access to
        // this engine over TCP instead, which is what such containers (e.g. Testcontainers' Ryuk) actually want.
        if (dockerSocketMountDockerHost is not null && DockerSocketMount.IsSoleDockerSocketBind(request.HostConfig))
        {
            command.AddRange(["--env", $"DOCKER_HOST={dockerSocketMountDockerHost}"]);
        }

        if (request.Entrypoint is { Length: > 0 }) command.AddRange(["--entrypoint", request.Entrypoint[0]]);
        foreach (var (key, value) in request.Labels ?? []) command.AddRange(["--label", $"{key}={value}"]);
        foreach (var binding in DockerPortBinding.Parse(request.HostConfig?.PortBindings)) command.AddRange(["--publish", binding.ToWslcPublishArgument()]);
        WslcCreateOptions.AddTo(command, request);

        if (ReadNetworkAttachment(request) is { } attachment)
        {
            if (!"default".Equals(attachment.NetworkName, StringComparison.OrdinalIgnoreCase))
                command.AddRange(["--network", attachment.NetworkName]);
            if (!string.IsNullOrWhiteSpace(attachment.IPv4Address)) command.AddRange(["--ip", attachment.IPv4Address]);
            foreach (var alias in attachment.Aliases) command.AddRange(["--network-alias", alias]);
        }

        command.Add(image);
        if (request.Entrypoint is { Length: > 1 }) command.AddRange(request.Entrypoint[1..]);
        command.AddRange(request.Cmd ?? []);
        return command;
    }

    private async Task RunMutationAsync(IReadOnlyList<string> command, CancellationToken ct)
    {
        ThrowIfDisposed();
        var result = await _commandRunner.RunAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            ThrowMutationFailure(command, result, null);
        }
    }

    private static void ThrowMutationFailure(IReadOnlyList<string> command, WslcCommandResult result, string? requestedName)
    {
        var detail = (string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError).Trim();
        if (!string.IsNullOrWhiteSpace(requestedName)
            && (detail.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("already in use", StringComparison.OrdinalIgnoreCase)))
        {
            throw new DockerApiException(StatusCodes.Status409Conflict,
                $"Conflict. The container name \"/{requestedName}\" is already in use.");
        }

        throw new DockerApiException(StatusCodes.Status500InternalServerError,
            $"wslc {string.Join(' ', command)} failed: {detail}");
    }

    private static string? ReadCreatedContainerId(string output)
    {
        var trimmed = output.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return null;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                        return property.Value.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
    }

    private static JsonElement Detail(WslcCatalogContainer container,
        IReadOnlyDictionary<string, JsonElement> inspected) =>
        inspected.TryGetValue(container.Id, out var detail) ? detail : default;

    private static object ToListResponse(WslcCatalogContainer container,
        IReadOnlyDictionary<string, JsonElement> inspected, IReadOnlyDictionary<string, string> networkIds)
    {
        var detail = Detail(container, inspected);
        return new
        {
            container.Id,
            Names = new[] { "/" + container.Name.TrimStart('/') },
            // Docker reports the reference the container was created from, and the image digest separately.
            Image = ReadConfigString(detail, "Image") ?? container.Image,
            ImageID = ReadString(detail, "Image") ?? container.Image,
            Command = ToListCommand(detail),
            Created = container.CreatedAt,
            State = container.DockerState,
            // WSLC's list reports Docker's own status text; older releases omit it.
            Status = string.IsNullOrWhiteSpace(container.Status)
                ? container.DockerState switch { "running" => "Up", "created" => "Created", _ => "Exited" }
                : container.Status,
            Labels = ToListLabels(detail),
            Ports = ToListPorts(detail),
            NetworkSettings = new { Networks = WithNetworkIds(ToListNetworks(detail), networkIds) },
        };
    }

    /// <summary>
    /// Reads labels from inspect rather than the listing. WSLC renders list labels as one comma-joined string,
    /// which cannot be split safely because label values may themselves contain commas.
    /// </summary>
    private static JsonElement ToListLabels(JsonElement detail) =>
        detail.ValueKind == JsonValueKind.Object
        && detail.TryGetProperty("Labels", out var labels)
        && labels.ValueKind == JsonValueKind.Object
            ? labels
            : EmptyJsonObject;

    /// <summary>Rebuilds the container command, which the listing reports only as truncated display text.</summary>
    private static string ToListCommand(JsonElement detail)
    {
        if (detail.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("Config", out var config)
            || config.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var name in (string[])["Entrypoint", "Cmd"])
        {
            if (!config.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) continue;
            parts.AddRange(value.EnumerateArray()
                .Where(argument => argument.ValueKind == JsonValueKind.String)
                .Select(argument => argument.GetString() ?? string.Empty));
        }

        return string.Join(' ', parts);
    }

    /// <summary>Projects the inspected port bindings onto Docker's flat list-response port shape.</summary>
    private static object[] ToListPorts(JsonElement detail)
    {
        if (detail.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("Ports", out var ports)
            || ports.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var listed = new List<object>();
        foreach (var port in ports.EnumerateObject())
        {
            var separator = port.Name.IndexOf('/');
            if (!int.TryParse(separator < 0 ? port.Name : port.Name[..separator], out var privatePort)) continue;
            var type = separator < 0 ? "tcp" : port.Name[(separator + 1)..];
            if (port.Value.ValueKind != JsonValueKind.Array || port.Value.GetArrayLength() == 0)
            {
                // Docker reports an exposed but unpublished port without a host address or public port.
                listed.Add(new { PrivatePort = privatePort, Type = type });
                continue;
            }

            foreach (var binding in port.Value.EnumerateArray())
            {
                listed.Add(new
                {
                    IP = ReadString(binding, "HostIp"),
                    PrivatePort = privatePort,
                    PublicPort = int.TryParse(ReadString(binding, "HostPort"), out var publicPort) ? publicPort : 0,
                    Type = type,
                });
            }
        }

        return [.. listed];
    }

    private static JsonObject WithNetworkIds(JsonElement networks, IReadOnlyDictionary<string, string> networkIds)
    {
        var result = JsonObject.Create(networks) ?? [];
        foreach (var (name, endpoint) in result)
        {
            if (endpoint is JsonObject settings && networkIds.TryGetValue(name, out var id)) settings["NetworkID"] = id;
        }

        return result;
    }

    private static JsonElement ToListNetworks(JsonElement detail) =>
        detail.ValueKind == JsonValueKind.Object
        && detail.TryGetProperty("NetworkSettings", out var networkSettings)
        && networkSettings.ValueKind == JsonValueKind.Object
        && networkSettings.TryGetProperty("Networks", out var networks)
        && networks.ValueKind == JsonValueKind.Object
            ? networks
            : EmptyJsonObject;

    private static string? ReadConfigString(JsonElement detail, string name) =>
        detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("Config", out var config)
            ? ReadString(config, name) is { Length: > 0 } value ? value : null
            : null;

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool HasExplicitPortBinding(string exposedPort, Dictionary<string, List<DockerHostPortBinding>?>? bindings)
    {
        var separator = exposedPort.IndexOf('/');
        var exposedNumber = separator < 0 ? exposedPort : exposedPort[..separator];
        return bindings?.Keys.Any(binding =>
        {
            var bindingSeparator = binding.IndexOf('/');
            return (bindingSeparator < 0 ? binding : binding[..bindingSeparator])
                .Equals(exposedNumber, StringComparison.Ordinal);
        }) == true;
    }

    private static RegistryAuthKind ClassifyRegistryAuth(string registryAuth)
    {
        if (string.IsNullOrWhiteSpace(registryAuth) || registryAuth.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return RegistryAuthKind.Anonymous;
        }

        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(registryAuth));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return RegistryAuthKind.Malformed;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (IsCredentialProperty(property.Name) && HasCredentialValue(property.Value))
                {
                    return RegistryAuthKind.Credentialed;
                }
            }

            return RegistryAuthKind.Anonymous;
        }
        catch (FormatException)
        {
            return RegistryAuthKind.Malformed;
        }
        catch (JsonException)
        {
            return RegistryAuthKind.Malformed;
        }
    }

    private static bool IsCredentialProperty(string name) => name.Equals("username", StringComparison.OrdinalIgnoreCase)
        || name.Equals("password", StringComparison.OrdinalIgnoreCase)
        || name.Equals("identitytoken", StringComparison.OrdinalIgnoreCase)
        || name.Equals("registrytoken", StringComparison.OrdinalIgnoreCase)
        || name.Equals("auth", StringComparison.OrdinalIgnoreCase);

    private static bool HasCredentialValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => false,
        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
        _ => true,
    };

    private enum RegistryAuthKind
    {
        Anonymous,
        Credentialed,
        Malformed,
    }

    private static void ValidateArchiveDestinationPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Archive destination path is required.");
        }

        if (!path.StartsWith('/') || path.Any(char.IsControl))
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest,
                "Archive destination path must be an absolute Unix path without control characters.");
        }
    }

    private static void RejectUnsupportedConfiguration(DockerCreateContainerRequest request, Uri? dockerSocketMountDockerHost)
    {
        if (request.HostConfig?.Privileged == true) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Privileged containers are not supported by the WSLC Docker socket yet.");
        if (request.ExposedPorts is { Count: > 0 } && request.ExposedPorts.Keys.Any(port => !HasExplicitPortBinding(port, request.HostConfig?.PortBindings))) throw new DockerApiException(StatusCodes.Status501NotImplemented, "ExposedPorts without a matching explicit port binding are not supported by the WSLC Docker socket yet.");
        // "host"/"none" have no WSLC equivalent, and "container:<id>" (sharing another container's network
        // namespace) has no --network argument that maps onto it; a user-defined network name, however, is
        // passed straight through to wslc's own --network flag below.
        if (request.HostConfig?.NetworkMode is { Length: > 0 } networkMode
            && (networkMode.Equals("host", StringComparison.OrdinalIgnoreCase)
                || networkMode.Equals("none", StringComparison.OrdinalIgnoreCase)
                || networkMode.StartsWith("container:", StringComparison.OrdinalIgnoreCase)))
        {
            throw new DockerApiException(StatusCodes.Status501NotImplemented,
                $"Network mode '{networkMode}' is not supported by the WSLC Docker socket.");
        }
        if (request.HostConfig?.Binds is { Length: > 0 } || request.HostConfig?.Mounts is { Count: > 0 } || request.HostConfig?.Tmpfs is { Count: > 0 })
        {
            var isSoleDockerSocketBind = DockerSocketMount.IsSoleDockerSocketBind(request.HostConfig);
            if (!isSoleDockerSocketBind) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Bind mounts, volumes, tmpfs mounts, and Docker socket mounts are not supported by the WSLC Docker socket yet.");
            if (dockerSocketMountDockerHost is null) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Docker socket mounts are only supported when containers may reach this engine over TCP instead of a mounted socket; WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS turns that off.");
        }

        if (request.NetworkingConfig?.EndpointsConfig is { Count: > 1 }) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Attaching to more than one network at creation time is not supported by the WSLC Docker socket.");
        if (ReadNetworkAttachment(request)?.Links is { Count: > 0 }) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Container links are not supported by the WSLC Docker socket.");
        if (ReadNetworkAttachment(request)?.IPv6Address is { Length: > 0 }) throw new DockerApiException(StatusCodes.Status501NotImplemented, "Assigning an IPv6 address at container creation is not supported by the WSLC Docker socket yet.");
    }

    private readonly record struct DockerNetworkAttachment(string NetworkName, string? IPv4Address, string? IPv6Address, IReadOnlyList<string> Aliases, IReadOnlyList<string> Links);

    /// <summary>
    /// Resolves the single network a create request asks to attach to, from whichever of Docker's two
    /// overlapping ways of expressing it the client used: <c>HostConfig.NetworkMode</c> names a network with no
    /// further per-endpoint detail, while <c>NetworkingConfig.EndpointsConfig</c> keys on the network name and
    /// carries the IP/alias/link detail for it. <see cref="RejectUnsupportedConfiguration"/> already rules out
    /// <c>NetworkMode</c> values ("host", "none", "container:...") that aren't a plain network name by this point.
    /// </summary>
    private static DockerNetworkAttachment? ReadNetworkAttachment(DockerCreateContainerRequest request)
    {
        var networkMode = request.HostConfig?.NetworkMode;
        var fromNetworkMode = !string.IsNullOrWhiteSpace(networkMode)
            && !networkMode.Equals("default", StringComparison.OrdinalIgnoreCase)
            && !networkMode.Equals("bridge", StringComparison.OrdinalIgnoreCase)
            ? networkMode
            : null;

        if (request.NetworkingConfig?.EndpointsConfig is not { Count: 1 } endpoints)
        {
            return fromNetworkMode is null ? null : new DockerNetworkAttachment(fromNetworkMode, null, null, [], []);
        }

        var entry = endpoints.Single();
        var endpointConfig = entry.Value is JsonElement { ValueKind: JsonValueKind.Object } element ? element : default;
        return new DockerNetworkAttachment(
            entry.Key,
            ReadEndpointConfigString(endpointConfig, "IPAMConfig", "IPv4Address"),
            ReadEndpointConfigString(endpointConfig, "IPAMConfig", "IPv6Address"),
            ReadEndpointConfigStringArray(endpointConfig, "Aliases"),
            ReadEndpointConfigStringArray(endpointConfig, "Links"));
    }

    private static string? ReadEndpointConfigString(JsonElement endpointConfig, string objectName, string propertyName) =>
        endpointConfig.ValueKind == JsonValueKind.Object
        && endpointConfig.TryGetProperty(objectName, out var inner)
        && inner.ValueKind == JsonValueKind.Object
        && inner.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> ReadEndpointConfigStringArray(JsonElement endpointConfig, string propertyName) =>
        endpointConfig.ValueKind == JsonValueKind.Object
        && endpointConfig.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.Array
            ?
            [
                .. value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty),
            ]
            : [];

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
