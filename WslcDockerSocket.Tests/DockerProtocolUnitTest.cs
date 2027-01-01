using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using WslcDockerSocket.Api;
using WslcDockerSocket.Api.Contracts;
using WslcDockerSocket.Engine;
using WslcDockerSocket.Hosting;

namespace WslcDockerSocket.Tests;

public sealed class DockerProtocolUnitTest
{
    [Theory]
    [InlineData("alpine", "docker.io/library/alpine:latest")]
    [InlineData("alpine:3.20.3", "docker.io/library/alpine:3.20.3")]
    [InlineData("ghcr.io/Org/App:Release", "ghcr.io/org/app:release")]
    [InlineData("index.docker.io/library/alpine", "docker.io/library/alpine:latest")]
    public void ImageReferenceCanonicalizesDockerCompatibleNames(string input, string expected)
    {
        Assert.Equal(expected, DockerImageReference.Parse(input).CanonicalName);
    }

    [Fact]
    public void TcpAndUdpBindingsForTheSameContainerPortRemainDistinct()
    {
        var bindings = DockerPortBinding.Parse(new Dictionary<string, List<DockerHostPortBinding>?>
        {
            ["8080/tcp"] = [new DockerHostPortBinding { HostPort = "18080" }],
            ["8080/udp"] = [new DockerHostPortBinding { HostPort = "28080" }],
        });

        var response = DockerPortBinding.ToDockerResponse(bindings, new Dictionary<DockerPortKey, ushort>
        {
            [bindings[0].Key] = 18080,
            [bindings[1].Key] = 28080,
        });

        Assert.Contains("18080", JsonSerializer.Serialize(response["8080/tcp"]), StringComparison.Ordinal);
        Assert.Contains("28080", JsonSerializer.Serialize(response["8080/udp"]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    public void UnspecifiedTcpHostPortIsAllocatedBeforeWslcPublish(string hostPort)
    {
        var binding = Assert.Single(DockerPortBinding.Parse(new Dictionary<string, List<DockerHostPortBinding>?>
        {
            ["8080/tcp"] = [new DockerHostPortBinding { HostPort = hostPort }],
        }));

        var publish = binding.ToWslcPublishArgument();
        var separator = publish.IndexOf(':');

        Assert.True(separator > 0);
        Assert.True(ushort.TryParse(publish[..separator], out var allocatedPort));
        Assert.NotEqual((ushort)0, allocatedPort);
        Assert.Equal("8080", publish[(separator + 1)..]);
    }

    [Fact]
    public void RuntimeInspectionKeepsProtocolInResolvedPortKeys()
    {
        const string inspect = "{\"ports\":[{\"ContainerPort\":8080,\"HostPort\":18080,\"Protocol\":\"tcp\"},{\"ContainerPort\":8080,\"HostPort\":28080,\"Protocol\":\"udp\"}]}";

        var result = DockerPortBinding.ParseRuntimeInspect(inspect);

        Assert.Equal((ushort)18080, result[new DockerPortKey(8080, PortProtocol.TCP)]);
        Assert.Equal((ushort)28080, result[new DockerPortKey(8080, PortProtocol.UDP)]);
    }

    [Fact]
    public void OnlyTheCurrentUserIsLetInByDefaultAndAtLeastOneListenerIsRequired()
    {
        var defaultOptions = DockerSocketOptions.From(new ConfigurationBuilder().AddInMemoryCollection().Build());
        Assert.False(defaultOptions.EnableTcp);
        Assert.False(defaultOptions.DisableContainerAccess);
        Assert.False(defaultOptions.DisableNamedPipe);
        Assert.False(defaultOptions.AllowLocalUsers);
        Assert.Equal("host.wslc.internal", defaultOptions.ContainerHost);

        var noListener = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WSLC_DOCKER_SOCKET_DISABLE_NAMED_PIPE"] = "true",
            ["WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS"] = "true",
        }).Build();
        Assert.Throws<InvalidOperationException>(() => DockerSocketOptions.From(noListener));
    }

    [Theory]
    [InlineData("WSLC_DOCKER_SOCKET_DISABLE_CONTAINER_ACCESS")]
    // The name released versions used keeps turning the listener off.
    [InlineData("WSLC_DOCKER_SOCKET_DISABLE_HYPERV_TCP")]
    public void ContainerAccessCanBeTurnedOff(string name)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [name] = "true" }).Build();

        Assert.True(DockerSocketOptions.From(configuration).DisableContainerAccess);
    }

    [Theory]
    [InlineData("127.0.0.1:2375", null, true)]
    [InlineData("localhost:2375", null, true)]
    [InlineData("[::1]:2375", null, true)]
    [InlineData("host.wslc.internal:2375", null, true)]
    [InlineData("127.0.0.1:2375", "http://127.0.0.1:2375", true)]
    // A page that rebound its domain to this machine, and pages sending requests here.
    [InlineData("attacker.example:2375", null, false)]
    [InlineData("127.0.0.1:2375", "https://attacker.example", false)]
    [InlineData("127.0.0.1:2375", "null", false)]
    public void RequestsFromWebPagesAreToldApartFromDockerClients(string host, string? origin, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(host);
        if (origin is not null) context.Request.Headers.Origin = origin;

        Assert.Equal(expected, DockerClientRequest.IsExpected(context.Request, "host.wslc.internal"));
    }

    [Fact]
    public async Task ALoopbackPeerOfThisUserIsRecognized()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var local = (System.Net.IPEndPoint)listener.LocalEndpoint;
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(local, ct);
        using var accepted = await listener.AcceptTcpClientAsync(ct);

        Assert.True(LoopbackPeer.IsCurrentUser((System.Net.IPEndPoint)accepted.Client.RemoteEndPoint!, local));
        // Nothing holds this port, so there is no process to vouch for.
        Assert.False(LoopbackPeer.IsCurrentUser(new(System.Net.IPAddress.Loopback, 1), local));
    }
}
