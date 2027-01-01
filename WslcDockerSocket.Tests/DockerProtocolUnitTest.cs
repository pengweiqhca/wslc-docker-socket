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
    public void TcpListenerIsOptInAndAtLeastOneListenerIsRequired()
    {
        var defaultOptions = DockerSocketOptions.From(new ConfigurationBuilder().AddInMemoryCollection().Build());
        Assert.False(defaultOptions.EnableTcp);
        Assert.False(defaultOptions.DisableHyperVTcp);
        Assert.False(defaultOptions.DisableNamedPipe);

        var noListener = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WSLC_DOCKER_SOCKET_DISABLE_NAMED_PIPE"] = "true",
            ["WSLC_DOCKER_SOCKET_DISABLE_HYPERV_TCP"] = "true",
        }).Build();
        Assert.Throws<InvalidOperationException>(() => DockerSocketOptions.From(noListener));
    }
}
