namespace WslcDockerSocket.Hosting;

/// <summary>
/// The Docker endpoint advertised to containers that request a Docker-socket bind mount (e.g. Testcontainers'
/// Ryuk), in place of a real bind mount WSLC cannot provide. Absent when containers may not reach this engine.
/// </summary>
internal sealed record DockerSocketMountAdvertisement(Uri? DockerHost)
{
    public static readonly DockerSocketMountAdvertisement None = new((Uri?)null);
}
