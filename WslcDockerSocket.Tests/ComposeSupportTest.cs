using Microsoft.AspNetCore.Http;
using WslcDockerSocket.Api;
using WslcDockerSocket.Engine;
using RecordingRunner = WslcDockerSocket.Tests.WslcCliDefaultScopeTest.RecordingRunner;

namespace WslcDockerSocket.Tests;

/// <summary>What Docker Compose needs to recreate and remove a project.</summary>
public sealed class ComposeSupportTest
{
    private const string NetworkId = "7d3fd78feb97907dc1c46767af7f5a2bfd2a271fc08d85798af35500e0936757";

    [Fact]
    public async Task ARenameGoesToTheEngineAndTheNewNameIsListedFromThenOn()
    {
        var engineApi = new FakeEngine(_ => FakeEngine.Json(string.Empty, 204));
        var runner = Runner(engineApi, inspectedName: "old");
        using var engine = new WslcDockerEngine(runner, new WslRuntimeDiagnosticsProvider());
        var ct = TestContext.Current.CancellationToken;

        await engine.RenameContainerAsync("old", "/new name", ct);

        Assert.Equal("/containers/abc/rename?name=new%20name", Assert.Single(engineApi.Requests).Path);
        // wslc's listing still says "old".
        Assert.Equal("abc", (await new Listed(engine).ResolveAsync("new name", ct)).Id);
        await Assert.ThrowsAsync<DockerApiException>(() => new Listed(engine).ResolveAsync("old", ct));
    }

    [Fact]
    public async Task NamesChangedBeforeTheAdapterStartedAreReadFromInspect()
    {
        var runner = Runner(new FakeEngine(_ => throw new InvalidOperationException("unexpected")), inspectedName: "new");
        var catalog = new WslcCliContainerCatalog(runner);
        var ct = TestContext.Current.CancellationToken;

        await catalog.RecoverNamesAsync(ct);

        Assert.Equal("new", Assert.Single(await catalog.ListAsync(ct)).Name);
    }

    [Fact]
    public async Task ListedNetworksCarryTheirIds()
    {
        using var engine = new WslcDockerEngine(
            Runner(new FakeEngine(_ => throw new InvalidOperationException("unexpected")), inspectedName: "old"),
            new WslRuntimeDiagnosticsProvider());

        var containers = await engine.ListContainersAsync(new QueryCollection(), TestContext.Current.CancellationToken);

        var listed = JsonSerializer.SerializeToElement(Assert.Single(containers));
        Assert.Equal(NetworkId, listed.GetProperty("NetworkSettings").GetProperty("Networks")
            .GetProperty("proj_default").GetProperty("NetworkID").GetString());
    }

    [Theory]
    [InlineData("proj_default")]
    [InlineData(NetworkId)]
    [InlineData("7d3fd78feb97")]
    public async Task ANetworkIsFoundByNameFullIdOrShortId(string reference)
    {
        var runner = Runner(new FakeEngine(_ => throw new InvalidOperationException("unexpected")), inspectedName: "old");

        var network = await new WslcCliResourceCatalog(runner)
            .InspectAsync("network", reference, TestContext.Current.CancellationToken);

        Assert.Equal(NetworkId, network.GetProperty("Id").GetString());
        Assert.Contains("--no-trunc", runner.Commands[0]);
    }

    [Theory]
    [InlineData("data_old")]
    [InlineData("dat")]
    public async Task RemovingAVolumeNeverTakesOneWhoseNameMerelyBeginsTheSame(string name)
    {
        var runner = new RecordingRunner(new WslcCommandResult("{\"Name\":\"data\"}", string.Empty, 0));

        var exception = await Assert.ThrowsAsync<DockerApiException>(() =>
            new WslcCliResourceCatalog(runner).RemoveAsync("volume", name, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("remove"));
    }

    private static RecordingRunner Runner(FakeEngine engineApi, string inspectedName) => new(command => command[0] switch
    {
        "network" => command[1] == "list"
            ? new WslcCommandResult($$"""{"ID":"{{NetworkId}}","Name":"proj_default"}""", string.Empty, 0)
            : new WslcCommandResult($$"""[{"Id":"{{NetworkId}}","Name":"proj_default"}]""", string.Empty, 0),
        _ => command[1] == "inspect"
            ? new WslcCommandResult(
                "[{\"Id\":\"abc\",\"Name\":\"" + inspectedName + "\",\"NetworkSettings\":{\"Networks\":{\"proj_default\":{}}}}]",
                string.Empty, 0)
            : new WslcCommandResult("""{"Id":"abc","Name":"old","Image":"redis","State":2}""", string.Empty, 0),
    })
    {
        Engine = engineApi.Connect,
    };

    /// <summary>Resolves a name the way every container request does, through the engine under test.</summary>
    private sealed class Listed(WslcDockerEngine engine)
    {
        public async Task<(string Id, object Entry)> ResolveAsync(string name, CancellationToken ct)
        {
            var containers = await engine.ListContainersAsync(new QueryCollection(), ct);
            var match = containers.Select(container => JsonSerializer.SerializeToElement(container))
                .Where(container => container.GetProperty("Names")[0].GetString() == "/" + name)
                .ToList();
            return match.Count == 1
                ? (match[0].GetProperty("Id").GetString()!, match[0])
                : throw new DockerApiException(StatusCodes.Status404NotFound, name);
        }
    }
}
