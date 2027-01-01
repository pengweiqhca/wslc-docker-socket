using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using WslcDockerSocket.Api;
using WslcDockerSocket.Api.Contracts;
using WslcDockerSocket.Engine;
using WslcDockerSocket.Hosting;
using RecordingRunner = WslcDockerSocket.Tests.WslcCliDefaultScopeTest.RecordingRunner;

namespace WslcDockerSocket.Tests;

public sealed class ExecTest
{
    private static readonly string ExecId = new('a', 64);

    [Fact]
    public async Task CreatePassesTheRequestToTheEngineForTheContainerWslcResolved()
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json($$"""{"Id":"{{ExecId}}"}""", 201));
        var runner = Runner(engineApi);
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var id = await engine.CreateExecAsync("demo", new DockerExecCreateRequest
        {
            Cmd = ["sh", "-c", "env"],
            Env = ["A=1", "B"],
            WorkingDir = "/srv",
            User = "1000",
            Tty = true,
            AttachStdin = true,
            AttachStdout = true,
        }, TestContext.Current.CancellationToken);

        Assert.Equal(ExecId, id);
        var request = Assert.Single(engineApi.Requests);
        Assert.Equal("/containers/container-1/exec", request.Path);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal(["sh", "-c", "env"], body.RootElement.GetProperty("Cmd").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["A=1", "B"], body.RootElement.GetProperty("Env").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("/srv", body.RootElement.GetProperty("WorkingDir").GetString());
        Assert.Equal("1000", body.RootElement.GetProperty("User").GetString());
        Assert.True(body.RootElement.GetProperty("Tty").GetBoolean());
        Assert.True(body.RootElement.GetProperty("AttachStdin").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("Privileged", out _));
    }

    [Fact]
    public async Task PrivilegedExecNeverReachesTheEngine()
    {
        var engineApi = new FakeEngine(_ => throw new InvalidOperationException("unexpected"));
        var runner = Runner(engineApi);
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.CreateExecAsync("demo",
            new DockerExecCreateRequest { Cmd = ["sh"], Privileged = true }, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status501NotImplemented, exception.StatusCode);
        Assert.Equal(0, engineApi.Connections);
    }

    [Theory]
    [InlineData("../../containers/json")]
    [InlineData("..%2F..%2Fcontainers%2Fjson")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task OnlyAnEngineShapedExecIdReachesTheEngine(string id)
    {
        // The id becomes part of an engine request path, where anything else could address another endpoint.
        var engineApi = new FakeEngine(_ => throw new InvalidOperationException("unexpected"));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;
        var start = new DockerExecStartRequest();

        foreach (var call in new Func<Task>[]
                 {
                     () => engine.InspectExecAsync(id, ct), () => engine.ResizeExecAsync(id, 1, 1, ct),
                     () => engine.StartExecAsync(id, start, ct), () => engine.AttachExecAsync(id, start, ct),
                 })
        {
            var exception = await Assert.ThrowsAsync<DockerApiException>(call);
            Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        }

        Assert.Equal(0, engineApi.Connections);
    }

    [Fact]
    public async Task ResizeIsForwardedAndAnEngineRefusalKeepsItsStatusAndMessage()
    {
        var engineApi = new FakeEngine(request => request.Path.Contains("resize", StringComparison.Ordinal)
            ? FakeEngine.Json(string.Empty)
            : FakeEngine.Json("""{"message":"Container abc is paused"}""", 409));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;

        await engine.ResizeExecAsync(ExecId, 30, 100, ct);
        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.InspectExecAsync(ExecId, ct));

        Assert.Equal($"/exec/{ExecId}/resize?h=30&w=100", engineApi.Requests.First().Path);
        Assert.Equal(StatusCodes.Status409Conflict, exception.StatusCode);
        Assert.Equal("Container abc is paused", exception.Message);
    }

    [Theory]
    [InlineData(false, """{"Detach":false,"Tty":false}""")]
    [InlineData(true, """{"Detach":false,"Tty":true,"ConsoleSize":[30,100]}""")]
    public async Task UpgradedStartRelaysTheEngineConnection(bool tty, string expectedStartBody)
    {
        var engineApi = new FakeEngine(request => request.Method == "GET"
            ? FakeEngine.Json("""{"OpenStdin":false}""")
            : FakeEngine.Upgrade("exec output"));

        // The console size is only meaningful, and only accepted by the engine, with a terminal.
        var response = await HijackAsync(engineApi,
            $$"""{"Detach":false,"Tty":{{(tty ? "true" : "false")}},"ConsoleSize":[30,100]}""", string.Empty);

        Assert.StartsWith("HTTP/1.1 101 ", response, StringComparison.Ordinal);
        Assert.EndsWith("\r\n\r\nexec output", response, StringComparison.Ordinal);
        Assert.Equal(expectedStartBody, engineApi.Requests.Single(request => request.Method == "POST").Body);
    }

    [Fact]
    public async Task InputSentWithAndAfterTheStartRequestReachesTheExecAndItsEndIsSignalled()
    {
        var engineApi = new FakeEngine(request => request.Method == "GET"
            ? FakeEngine.Json("""{"OpenStdin":true}""")
            : FakeEngine.Upgrade("done", waitForInput: true));

        var response = await HijackAsync(engineApi, """{"Tty":false}""", "piped input");

        Assert.Equal("piped input", await engineApi.UpgradedInput.Task);
        Assert.EndsWith("done", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownExecIsAnsweredWithAnError()
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json("""{"message":"No such exec instance: x"}""", 404));

        var response = await HijackAsync(engineApi, "{}", string.Empty);

        Assert.StartsWith("HTTP/1.1 404 ", response, StringComparison.Ordinal);
        Assert.Contains("No such exec instance", response, StringComparison.Ordinal);
    }

    private static RecordingRunner Runner(FakeEngine engineApi) =>
        new(new WslcCommandResult("{\"Id\":\"container-1\",\"Name\":\"demo\",\"Image\":\"redis\",\"State\":2}",
            string.Empty, 0))
        {
            Engine = engineApi.Connect,
        };

    private static async Task<string> HijackAsync(FakeEngine engineApi, string startBody, string standardInput)
    {
        var ct = TestContext.Current.CancellationToken;
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var input = new Pipe();
        var output = new Pipe();
        await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(
            $"POST /v1.43/exec/{ExecId}/start HTTP/1.1\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n" +
            $"Content-Length: {startBody.Length}\r\n\r\n{startBody}{standardInput}"), ct);
        // A client that has nothing more to send half-closes, which Kestrel reports as a closed connection.
        await input.Writer.CompleteAsync();
        using var closed = new CancellationTokenSource();
        var connection = new DefaultConnectionContext
        {
            Transport = new Transport(input.Reader, output.Writer),
            ConnectionClosed = closed.Token,
        };
        var response = new MemoryStream();
        var reading = output.Reader.CopyToAsync(response, ct);

        await new DockerExecHijackConnectionHandler(engine).HandleAsync(connection, _ => Task.CompletedTask)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        await reading;
        return Encoding.UTF8.GetString(response.ToArray());
    }

    private sealed record Transport(PipeReader Input, PipeWriter Output) : IDuplexPipe;
}
