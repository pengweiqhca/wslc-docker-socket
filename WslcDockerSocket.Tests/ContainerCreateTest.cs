using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using WslcDockerSocket.Api;
using WslcDockerSocket.Api.Contracts;
using WslcDockerSocket.Engine;
using WslcDockerSocket.Hosting;
using RecordingRunner = WslcDockerSocket.Tests.WslcCliDefaultScopeTest.RecordingRunner;

namespace WslcDockerSocket.Tests;

public sealed class ContainerCreateTest
{
    private const string Image = "docker.io/library/alpine:latest";

    // What `docker create alpine` of Docker CLI sends: every field present, none of them asked for.
    private const string DockerCliDefaultRequest =
        """
        {"Hostname":"","Domainname":"","User":"","AttachStdin":false,"AttachStdout":true,"AttachStderr":true,"Tty":false,
        "OpenStdin":false,"StdinOnce":false,"Env":null,"Cmd":null,"Image":"alpine","Volumes":{},"WorkingDir":"",
        "Entrypoint":null,"Labels":{},"HostConfig":{"Binds":null,"ContainerIDFile":"","LogConfig":{"Type":"","Config":{}},
        "NetworkMode":"default","PortBindings":{},"RestartPolicy":{"Name":"no","MaximumRetryCount":0},"AutoRemove":false,
        "VolumeDriver":"","VolumesFrom":null,"ConsoleSize":[0,0],"CapAdd":null,"CapDrop":null,"CgroupnsMode":"","Dns":null,
        "DnsOptions":[],"DnsSearch":[],"ExtraHosts":null,"GroupAdd":null,"IpcMode":"","Cgroup":"","Links":null,
        "OomScoreAdj":0,"PidMode":"","Privileged":false,"PublishAllPorts":false,"ReadonlyRootfs":false,"SecurityOpt":null,
        "UTSMode":"","UsernsMode":"","ShmSize":0,"Isolation":"","CpuShares":0,"Memory":0,"NanoCpus":0,"CgroupParent":"",
        "BlkioWeight":0,"BlkioWeightDevice":[],"BlkioDeviceReadBps":[],"BlkioDeviceWriteBps":[],"BlkioDeviceReadIOps":[],
        "BlkioDeviceWriteIOps":[],"CpuPeriod":0,"CpuQuota":0,"CpuRealtimePeriod":0,"CpuRealtimeRuntime":0,"CpusetCpus":"",
        "CpusetMems":"","Devices":[],"DeviceCgroupRules":null,"DeviceRequests":null,"MemoryReservation":0,"MemorySwap":0,
        "MemorySwappiness":-1,"OomKillDisable":false,"PidsLimit":0,"Ulimits":[],"CpuCount":0,"CpuPercent":0,
        "IOMaximumIOps":0,"IOMaximumBandwidth":0,"MaskedPaths":null,"ReadonlyPaths":null},
        "NetworkingConfig":{"EndpointsConfig":{"default":{"IPAMConfig":null,"Links":null,"Aliases":null,"MacAddress":""}}}}
        """;

    [Fact]
    public async Task DockerCliDefaultsAddNoFlags()
    {
        var command = await CreateAsync(Deserialize(DockerCliDefaultRequest));

        Assert.Equal(["container", "create", "--pull", "never", "--name", "demo", Image], command);
    }

    [Fact]
    public async Task IdentityAndResourceSettingsBecomeWslcFlags()
    {
        var command = await CreateAsync(Deserialize(
            """
            {"Image":"alpine","User":"1000:1000","Domainname":"example.test","StopSignal":"SIGINT","StopTimeout":7,
            "OpenStdin":true,"HostConfig":{"NanoCpus":1500000000,"ShmSize":67108864,
            "Ulimits":[{"Name":"nofile","Soft":10,"Hard":20}],"Dns":["1.1.1.1","8.8.8.8"],"DnsOptions":["ndots:2"],
            "DnsSearch":["example.test"],"PublishAllPorts":true,
            "DeviceRequests":[{"Driver":"","Count":-1,"DeviceIDs":null,"Capabilities":[["gpu"]],"Options":{}}]}}
            """));

        Assert.Equal(
            [
                "container", "create", "--pull", "never", "--name", "demo", "--user", "1000:1000", "--domainname",
                "example.test", "--stop-signal", "SIGINT", "--stop-timeout", "7", "--interactive", "--cpus", "1.5",
                "--shm-size", "67108864", "--ulimit", "nofile=10:20", "--dns", "1.1.1.1", "--dns", "8.8.8.8",
                "--dns-option", "ndots:2", "--dns-search", "example.test", "--publish-all", "--gpus", "all", Image,
            ],
            command);
    }

    [Theory]
    [InlineData("""{"Test":["CMD-SHELL","curl -f x"],"Interval":1500000000,"Timeout":2000000000,"StartPeriod":3000000000,"Retries":4}""",
        "--health-cmd|curl -f x|--health-interval|1500000000ns|--health-timeout|2000000000ns|--health-start-period|3000000000ns|--health-retries|4")]
    [InlineData("""{"Test":["NONE"],"Interval":1500000000}""", "--no-healthcheck")]
    [InlineData("""{"Interval":5000000000}""", "--health-interval|5000000000ns")]
    [InlineData("""{"Test":["CMD","redis-cli","ping"]}""", "--health-cmd|'redis-cli' 'ping'")]
    // Quoted so that the shell hands each argument to the program as it was.
    [InlineData("""{"Test":["CMD","test","a b","it's","$HOME;x"]}""", "--health-cmd|'test' 'a b' 'it'\\''s' '$HOME;x'")]
    public async Task HealthCheckBecomesWslcFlags(string health, string flags)
    {
        var command = await CreateAsync(Deserialize($$"""{"Image":"alpine","Healthcheck":{{health}}}"""));

        Assert.Equal(["container", "create", "--pull", "never", "--name", "demo", .. flags.Split('|'), Image], command);
    }

    [Theory]
    [InlineData("""{"Healthcheck":{"StartInterval":1000}}""", "StartInterval")]
    [InlineData("""{"Volumes":{"/data":{}}}""", "Volumes")]
    [InlineData("""{"NetworkDisabled":true}""", "NetworkDisabled")]
    [InlineData("""{"HostConfig":{"ExtraHosts":["a:1.2.3.4"]}}""", "HostConfig.ExtraHosts")]
    [InlineData("""{"HostConfig":{"Init":true}}""", "HostConfig.Init")]
    [InlineData("""{"HostConfig":{"PidMode":"host"}}""", "HostConfig.PidMode")]
    [InlineData("""{"HostConfig":{"OomScoreAdj":-500}}""", "HostConfig.OomScoreAdj")]
    [InlineData("""{"HostConfig":{"Sysctls":{"net.core.somaxconn":"1"}}}""", "HostConfig.Sysctls")]
    [InlineData("""{"HostConfig":{"IpcMode":"host"}}""", "IPC mode")]
    [InlineData("""{"HostConfig":{"DeviceRequests":[{"Count":1,"Capabilities":[["gpu"]]}]}}""", "all GPUs")]
    public async Task SettingsWslcCannotExpressAreRejectedBeforeAnyCliCommand(string settings, string message)
    {
        var request = Deserialize(settings);
        request.Image = "alpine";
        var runner = CreatedContainerRunner();
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() =>
            engine.CreateContainerAsync("demo", request, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status501NotImplemented, exception.StatusCode);
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task CreatingFromAMissingImageReportsNotFoundSoThatTheClientPullsIt()
    {
        var runner = new RecordingRunner(new WslcCommandResult(string.Empty,
            "No such image: alpine:latest\nError code: WSLC_E_IMAGE_NOT_FOUND", 1));
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.CreateContainerAsync("demo",
            new DockerCreateContainerRequest { Image = "alpine" }, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        Assert.Equal("No such image: alpine", exception.Message);
    }

    [Fact]
    public async Task WorkingDirectoryBecomesTheWorkdirFlag()
    {
        var command = await CreateAsync(Deserialize("""{"Image":"alpine","WorkingDir":"/srv/a b"}"""));

        Assert.Equal(["container", "create", "--pull", "never", "--name", "demo", "--workdir", "/srv/a b", Image], command);
    }

    [Theory]
    [InlineData("""{"Image":"alpine","WorkingDir":"relative"}""", "absolute path")]
    [InlineData("""{"Image":"alpine","Env":["PATH"]}""", "KEY=value")]
    [InlineData("""{"Image":"alpine","Healthcheck":{"Test":["CMD"]}}""", "health check test")]
    public async Task InvalidCreateValuesAreRejectedBeforeAnyCliCommand(string json, string message)
    {
        var runner = CreatedContainerRunner();
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() =>
            engine.CreateContainerAsync("demo", Deserialize(json), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData("mine", "mine")]
    [InlineData("", "")]
    public void ConfiguredSessionWinsOverTheElevationDefault(string configured, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([
            new("WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS", "true"),
            new("WSLC_DOCKER_SOCKET_SESSION", configured),
        ]).Build();

        Assert.Equal(expected, DockerSocketOptions.From(configuration).Session);
    }

    private static DockerCreateContainerRequest Deserialize(string json) =>
        JsonSerializer.Deserialize<DockerCreateContainerRequest>(json, DockerJson.Options)!;

    private static async Task<IReadOnlyList<string>> CreateAsync(DockerCreateContainerRequest request)
    {
        var runner = CreatedContainerRunner();
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());
        await engine.CreateContainerAsync("demo", request, TestContext.Current.CancellationToken);
        return runner.Commands[0];
    }

    private static RecordingRunner CreatedContainerRunner() => new(command =>
        command.Take(2).SequenceEqual(["container", "create"])
            ? new WslcCommandResult("created-1\n", string.Empty, 0)
            : new WslcCommandResult("{\"Id\":\"created-1\",\"Name\":\"demo\",\"Image\":\"alpine\",\"State\":1}", string.Empty, 0));
}
