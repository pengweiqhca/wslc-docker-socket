using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using WslcDockerSocket.Api;
using WslcDockerSocket.Api.Contracts;
using WslcDockerSocket.Engine;
using WslcDockerSocket.Hosting;
using RecordingRunner = WslcDockerSocket.Tests.WslcCliDefaultScopeTest.RecordingRunner;

namespace WslcDockerSocket.Tests;

public sealed class ContainerCreateAndExecTest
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
    public async Task HealthCheckBecomesWslcFlags(string health, string flags)
    {
        var command = await CreateAsync(Deserialize($$"""{"Image":"alpine","Healthcheck":{{health}}}"""));

        Assert.Equal(["container", "create", "--pull", "never", "--name", "demo", .. flags.Split('|'), Image], command);
    }

    [Theory]
    [InlineData("""{"Healthcheck":{"Test":["CMD","curl","-f","x"]}}""", "shell-form")]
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

    [Fact]
    public async Task ExecPassesUserWorkingDirectoryAndEnvironment()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = RunningContainerRunner();
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exec = await engine.CreateExecAsync("demo", new DockerExecCreateRequest
        {
            Cmd = ["env"],
            User = "1000",
            WorkingDir = "/srv",
            Env = ["A=1", "B=x=y z", "C="],
        }, ct);
        await engine.StartExecAsync(exec.Id, ct);

        Assert.Equal(
            [
                "container", "exec", "--user", "1000", "--workdir", "/srv", "--env", "A=1", "--env", "B=x=y z", "--env",
                "C=", "container-1", "env",
            ],
            runner.Commands[^1]);
    }

    [Theory]
    [InlineData("SECRET")]
    [InlineData("=value")]
    public async Task ExecNeverPassesABareVariableNameToWslc(string variable)
    {
        // wslc would copy the value of a bare name from the adapter's own environment into the container.
        var runner = RunningContainerRunner();
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.CreateExecAsync("demo",
            new DockerExecCreateRequest { Cmd = ["env"], Env = [variable] }, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task ExecRejectsWhatItCannotServe(bool tty, bool stdin, bool privileged)
    {
        var runner = RunningContainerRunner();
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.CreateExecAsync("demo",
            new DockerExecCreateRequest { Cmd = ["sh"], Tty = tty, AttachStdin = stdin, Privileged = privileged },
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status501NotImplemented, exception.StatusCode);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task UpgradedExecStartSwitchesProtocolsAndAnswersAClientThatStoppedSending()
    {
        var ct = TestContext.Current.CancellationToken;
        // Over TCP, Docker's CLI half-closes while the command runs, which Kestrel reports as a closed connection.
        using var closed = new CancellationTokenSource();
        var runner = new RecordingRunner(command =>
        {
            if (command[1] == "exec") closed.Cancel();
            return command[1] == "list"
                ? new WslcCommandResult("{\"Id\":\"container-1\",\"Name\":\"demo\",\"Image\":\"redis\",\"State\":2}", string.Empty, 0)
                : new WslcCommandResult("uid=1000\n", string.Empty, 0);
        });
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());
        var exec = await engine.CreateExecAsync("demo", new DockerExecCreateRequest { Cmd = ["id"], User = "1000" }, ct);
        var input = new Pipe();
        var output = new Pipe();
        await input.Writer.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /v1.43/exec/{exec.Id}/start HTTP/1.1\r\nConnection: Upgrade\r\nUpgrade: tcp\r\nContent-Length: 0\r\n\r\n"), ct);
        var connection = new DefaultConnectionContext
        {
            Transport = new Transport(input.Reader, output.Writer),
            ConnectionClosed = closed.Token,
        };

        await new DockerExecHijackConnectionHandler(engine).HandleAsync(connection, _ => Task.CompletedTask);

        using var response = new MemoryStream();
        await output.Reader.CopyToAsync(response, ct);
        // Docker's CLI accepts nothing but 101 for an upgraded request.
        var text = Encoding.ASCII.GetString(response.ToArray());
        Assert.StartsWith("HTTP/1.1 101 ", text, StringComparison.Ordinal);
        Assert.EndsWith("uid=1000\n", text, StringComparison.Ordinal);
        Assert.Equal(["container", "exec", "--user", "1000", "container-1", "id"], runner.Commands[^1]);
    }

    [Theory]
    [InlineData("mine", "mine")]
    [InlineData("", "")]
    public void ConfiguredSessionWinsOverTheElevationDefault(string configured, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([
            new("WSLC_DOCKER_SOCKET_DISABLE_HYPERV_TCP", "true"),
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

    private static RecordingRunner RunningContainerRunner() => new(command =>
        command.SequenceEqual(["container", "list", "-a", "--format", "json"])
            ? new WslcCommandResult("{\"Id\":\"container-1\",\"Name\":\"demo\",\"Image\":\"redis\",\"State\":2}", string.Empty, 0)
            : new WslcCommandResult("uid=1000\n", string.Empty, 0));

    private sealed record Transport(PipeReader Input, PipeWriter Output) : IDuplexPipe;
}
