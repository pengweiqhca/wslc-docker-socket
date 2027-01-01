using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using WslcDockerSocket.Api;
using WslcDockerSocket.Api.Contracts;
using WslcDockerSocket.Engine;
using WslcDockerSocket.Hosting;
using RecordingRunner = WslcDockerSocket.Tests.WslcCliDefaultScopeTest.RecordingRunner;

namespace WslcDockerSocket.Tests;

/// <summary>The container requests that wslc cannot serve, and what depends on them.</summary>
public sealed class ContainerEngineTest
{
    private const string TerminalInspect = """{"Id":"container-1","Config":{"Tty":true,"OpenStdin":true}}""";

    [Theory]
    [InlineData(null, "/containers/container-1/wait")]
    [InlineData("next-exit", "/containers/container-1/wait?condition=next-exit")]
    [InlineData("removed", "/containers/container-1/wait?condition=removed")]
    public async Task WaitSendsTheHeadersAndThenTheEnginesResult(string? condition, string path)
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json("""{"StatusCode":7}"""));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;

        await engine.WaitForContainerAsync("demo", condition, context.Response, TestContext.Current.CancellationToken);

        Assert.Equal(path, Assert.Single(engineApi.Requests).Path);
        Assert.Equal("""{"StatusCode":7}""", Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public async Task WaitRejectsAnUnknownConditionBeforeReachingTheEngine()
    {
        var engineApi = new FakeEngine(_ => throw new InvalidOperationException("unexpected"));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.WaitForContainerAsync("demo",
            "running&x=1", new DefaultHttpContext().Response, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
        Assert.Equal(0, engineApi.Connections);
    }

    [Theory]
    [InlineData(null, "container|kill|container-1")]
    [InlineData("SIGINT", "container|kill|--signal|SIGINT|container-1")]
    public async Task KillUsesWslc(string? signal, string command)
    {
        var runner = Runner(new FakeEngine(_ => throw new InvalidOperationException("unexpected")));
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        await engine.KillContainerAsync("demo", signal, TestContext.Current.CancellationToken);

        Assert.Equal(command.Split('|'), runner.Commands[^1]);
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("-s")]
    [InlineData("INT; true")]
    public async Task KillRejectsASignalThatCouldBeReadAsSomethingElse(string signal)
    {
        var runner = Runner(new FakeEngine(_ => throw new InvalidOperationException("unexpected")));
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() =>
            engine.KillContainerAsync("demo", signal, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task KillingAContainerThatIsNotRunningIsAConflict()
    {
        var runner = Runner(new FakeEngine(_ => throw new InvalidOperationException("unexpected")), state: 3);
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() =>
            engine.KillContainerAsync("demo", null, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status409Conflict, exception.StatusCode);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("kill"));
    }

    [Fact]
    public async Task CreateWithATerminalAsksWslcForOne()
    {
        var runner = new RecordingRunner(command => command[1] == "create"
            ? new WslcCommandResult("container-1\n", string.Empty, 0)
            : Listed(2));
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        await engine.CreateContainerAsync("demo",
            new DockerCreateContainerRequest { Image = "alpine", Tty = true, OpenStdin = true },
            TestContext.Current.CancellationToken);

        Assert.Equal(
            ["container", "create", "--pull", "never", "--name", "demo", "--interactive", "--tty", "docker.io/library/alpine:latest"],
            runner.Commands[0]);
    }

    [Fact]
    public async Task InspectReportsTheTerminalAndInputThatWslcLeavesOut()
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json(TerminalInspect));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;

        var first = await engine.InspectContainerAsync("demo", ct);
        await engine.InspectContainerAsync("demo", ct);

        Assert.True(first.GetProperty("Config").GetProperty("Tty").GetBoolean());
        Assert.True(first.GetProperty("Config").GetProperty("OpenStdin").GetBoolean());
        // Fixed for a container's lifetime, so the engine is asked once.
        Assert.Single(engineApi.Requests);
    }

    [Fact]
    public async Task InspectStillAnswersWhenTheEngineCannotBeReached()
    {
        using var engine = new WslcDockerEngine(
            new RecordingRunner(command => command[1] == "inspect" ? Inspected() : Listed(2)),
            new WslRuntimeDiagnosticsProvider());

        var inspect = await engine.InspectContainerAsync("demo", TestContext.Current.CancellationToken);

        Assert.Equal("container-1", inspect.GetProperty("Id").GetString());
        Assert.False(inspect.GetProperty("Config").TryGetProperty("Tty", out _));
    }

    [Fact]
    public async Task LogsAreForwardedToTheEngineWithOnlyTheKnownParameters()
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json("log-bytes"));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;

        using var logs = await engine.GetLogsAsync("demo",
            Query("stdout=1&tail=0&since=1700000000.123456789&timestamps=1&follow=1&evil=1"), ct);

        Assert.Equal("log-bytes", await logs.Content.ReadAsStringAsync(ct));
        Assert.Equal("/containers/container-1/logs?stdout=1&tail=0&since=1700000000.123456789&timestamps=1&follow=1",
            Assert.Single(engineApi.Requests).Path);
    }

    [Fact]
    public async Task AttachRelaysTheEngineConnectionWithOnlyTheKnownParameters()
    {
        var engineApi = new FakeEngine(request => request.Method == "GET"
            ? FakeEngine.Json("""{"Config":{"Tty":false,"OpenStdin":true}}""")
            : FakeEngine.Upgrade("container output", waitForInput: true));
        var ct = TestContext.Current.CancellationToken;
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var input = new Pipe();
        var output = new Pipe();
        await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(
            "POST /v1.43/containers/demo/attach?stdin=1&stdout=1&stream=1&evil=1 HTTP/1.1\r\n" +
            "Connection: Upgrade\r\nUpgrade: tcp\r\nContent-Length: 0\r\n\r\npiped input"), ct);
        await input.Writer.CompleteAsync();
        var response = new MemoryStream();
        var reading = output.Reader.CopyToAsync(response, ct);

        await new DockerHijackConnectionHandler(engine)
            .HandleAsync(new DefaultConnectionContext { Transport = new Transport(input.Reader, output.Writer) },
                _ => Task.CompletedTask)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);
        await reading;

        Assert.Equal("/containers/container-1/attach?stdin=1&stdout=1&stream=1",
            engineApi.Requests.Single(request => request.Method == "POST").Path);
        Assert.Equal("piped input", await engineApi.UpgradedInput.Task);
        Assert.EndsWith("container output", Encoding.UTF8.GetString(response.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResizeAndCopyOutAreForwarded()
    {
        var engineApi = new FakeEngine(request => FakeEngine.Json(request.Method == "GET" ? "tar-bytes" : string.Empty));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;

        await engine.ResizeContainerAsync("demo", 30, 100, ct);
        using var archive = await engine.DownloadArchiveAsync("demo", "/data/a b", ct);

        Assert.Equal("tar-bytes", await archive.Content.ReadAsStringAsync(ct));
        Assert.Equal(["/containers/container-1/resize?h=30&w=100", "/containers/container-1/archive?path=%2Fdata%2Fa%20b"],
            engineApi.Requests.Select(request => request.Path));
    }

    private static QueryCollection Query(string query) =>
        new(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query));

    private static WslcCommandResult Listed(int state) =>
        new($$"""{"Id":"container-1","Name":"demo","Image":"redis","State":{{state}}}""", string.Empty, 0);

    private static WslcCommandResult Inspected() =>
        new("""[{"Id":"container-1","Name":"demo","Config":{"Image":"redis"}}]""", string.Empty, 0);

    private static RecordingRunner Runner(FakeEngine engineApi, int state = 2) =>
        new(command => command[1] == "inspect" ? Inspected() : Listed(state)) { Engine = engineApi.Connect };

    private sealed record Transport(PipeReader Input, PipeWriter Output) : IDuplexPipe;
}
