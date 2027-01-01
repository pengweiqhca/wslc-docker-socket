using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using Testcontainers.Kafka;
using Testcontainers.Redis;

namespace WslcDockerSocket.Tests;

public sealed class TestContainersTest
{
    private const string ExpectedDockerHost = "npipe://./pipe/" + Startup.PipeName;

    [Fact]
    public async Task RedisTest()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var container = new RedisBuilder("redis")
            .WithDockerEndpoint(ExpectedDockerHost)
            .Build();

        await container.StartAsync(ct);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, container.GetMappedPublicPort(6379), ct);
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task KafkaTest()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var container = new KafkaBuilder("confluentinc/cp-kafka:7.8.0")
            .WithDockerEndpoint(ExpectedDockerHost)
            .Build();

        await container.StartAsync(ct);
    }

    [Fact]
    public async Task LargeResourceMappingArrivesWhole()
    {
        var ct = TestContext.Current.CancellationToken;
        // Larger than Kestrel's default request limit, and far past where `wslc container cp -` cuts an archive off.
        var content = RandomNumberGenerator.GetBytes(40 * 1024 * 1024);
        await using var container = new ContainerBuilder("alpine:3.20.3")
            .WithDockerEndpoint(ExpectedDockerHost)
            .WithResourceMapping(content, "/data.bin")
            .WithEntrypoint("sleep", "300")
            .Build();

        await container.StartAsync(ct);
        var result = await container.ExecAsync(["sha256sum", "/data.bin"], ct);

        Assert.StartsWith(Convert.ToHexStringLower(SHA256.HashData(content)), result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RocketMqProxyStartsThroughTheWslcDockerSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetAvailableTcpPort();
        await using var container = new ContainerBuilder("apache/rocketmq:5.3.3")
            .WithDockerEndpoint(ExpectedDockerHost)
            .WithEnvironment("TZ", "Asia/Shanghai")
            .WithEnvironment("JAVA_OPT_EXT", "-server -Xms512m -Xmx512m -Xmn256m")
            .WithExposedPort(port)
            .WithPortBinding(port, port)
            .WithEntrypoint("sh", "-c")
            .WithCommand(GetStartupScript(port))
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("rocketmq-proxy startup successfully",
                    static options => options.WithTimeout(TimeSpan.FromMinutes(5)))
                .UntilCommandIsCompleted(
                    ["sh", "-c", "./mqadmin clusterList -n 127.0.0.1:9876 | grep -q DefaultCluster"],
                    static options =>
                        options.WithTimeout(TimeSpan.FromMinutes(3)).WithInterval(TimeSpan.FromSeconds(2))))
            .Build();

        await container.StartAsync(ct);

        Assert.Equal(port, container.GetMappedPublicPort(port));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        Assert.True(client.Connected);
    }

    private static int GetAvailableTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string GetStartupScript(int port) =>
        "printf 'brokerIP1=127.0.0.1\\n' >> ../conf/broker.conf; " +
        $"printf '{{\"rocketMQClusterName\":\"DefaultCluster\",\"grpcServerPort\":{port.ToString(CultureInfo.InvariantCulture)}}}' > ../conf/rmq-proxy.json; " +
        "./mqnamesrv > /tmp/namesrv.log 2>&1 & " +
        "sleep 8; " +
        "exec ./mqbroker -n 127.0.0.1:9876 --enable-proxy -c ../conf/broker.conf";
}
