using Microsoft.AspNetCore.Http;
using WslcDockerSocket.Api;
using WslcDockerSocket.Engine;
using RecordingRunner = WslcDockerSocket.Tests.WslcCliDefaultScopeTest.RecordingRunner;

namespace WslcDockerSocket.Tests;

public sealed class ArchiveTest
{
    [Theory]
    [InlineData(false, false, "")]
    [InlineData(true, false, "&noOverwriteDirNonDir=true")]
    [InlineData(false, true, "&copyUIDGID=true")]
    public async Task UploadStreamsTheArchiveToTheEngineForTheContainerWslcResolved(bool noOverwrite, bool copyUidGid,
        string flags)
    {
        var archive = "archive-payload"u8.ToArray();
        var engineApi = new FakeEngine(_ => FakeEngine.Json(string.Empty));
        var runner = Runner(engineApi);
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());

        await engine.CopyArchiveToContainerAsync("demo", "/srv/a b&c", noOverwrite, copyUidGid,
            new MemoryStream(archive), TestContext.Current.CancellationToken);

        var request = Assert.Single(engineApi.Requests);
        Assert.Equal("PUT", request.Method);
        // The path must stay one query value, whatever characters it holds.
        Assert.Equal("/containers/container-1/archive?path=%2Fsrv%2Fa%20b%26c" + flags, request.Path);
        Assert.Equal("archive-payload", request.Body);
        Assert.Equal(["container", "list", "-a", "--format", "json"], Assert.Single(runner.Commands));
    }

    [Fact]
    public async Task AnEngineRefusalKeepsItsStatusAndMessage()
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json("""{"message":"Could not find the file /nope"}""", 404));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.CopyArchiveToContainerAsync("demo",
            "/nope", false, false, new MemoryStream([1]), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        Assert.Equal("Could not find the file /nope", exception.Message);
    }

    [Fact]
    public async Task StatReturnsTheEnginesPathDescription()
    {
        var engineApi = new FakeEngine(_ => new FakeEngine.Reply(
            "HTTP/1.1 200 OK\r\nX-Docker-Container-Path-Stat: eyJuYW1lIjoidG1wIn0=\r\nContent-Length: 0\r\n\r\n"));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());

        var stat = await engine.StatArchiveAsync("demo", "/tmp", TestContext.Current.CancellationToken);

        Assert.Equal("eyJuYW1lIjoidG1wIn0=", stat);
        var request = Assert.Single(engineApi.Requests);
        Assert.Equal("HEAD", request.Method);
        Assert.Equal("/containers/container-1/archive?path=%2Ftmp", request.Path);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/line\nbreak")]
    public async Task AnInvalidPathNeverReachesTheEngine(string path)
    {
        var engineApi = new FakeEngine(_ => throw new InvalidOperationException("unexpected"));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;

        foreach (var call in new Func<Task>[]
                 {
                     () => engine.CopyArchiveToContainerAsync("demo", path, false, false, new MemoryStream(), ct),
                     () => engine.StatArchiveAsync("demo", path, ct),
                 })
        {
            var exception = await Assert.ThrowsAsync<DockerApiException>(call);
            Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
        }

        Assert.Equal(0, engineApi.Connections);
    }

    [Fact]
    public async Task AContainerWslcDoesNotKnowNeverReachesTheEngine()
    {
        // The engine also holds whatever was started behind wslc's back, which this adapter does not serve.
        var engineApi = new FakeEngine(_ => throw new InvalidOperationException("unexpected"));
        using var engine = new WslcDockerEngine(Runner(engineApi), new WslRuntimeDiagnosticsProvider());

        var exception = await Assert.ThrowsAsync<DockerApiException>(() => engine.CopyArchiveToContainerAsync("other",
            "/tmp", false, false, new MemoryStream(), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        Assert.Equal(0, engineApi.Connections);
    }

    private static RecordingRunner Runner(FakeEngine engineApi) =>
        new(new WslcCommandResult("{\"Id\":\"container-1\",\"Name\":\"demo\",\"Image\":\"redis\",\"State\":2}",
            string.Empty, 0))
        {
            Engine = engineApi.Connect,
        };
}
