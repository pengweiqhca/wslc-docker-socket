namespace WslcDockerSocket.Hosting;

using Microsoft.Extensions.Primitives;

/// <summary>
/// Keeps web pages away from the TCP listeners. A browser on this machine can send requests to a loopback port as
/// the current user; Docker's clients differ from it in the two headers a page cannot forge.
/// </summary>
internal static class DockerClientRequest
{
    public static bool IsExpected(HttpRequest request, string containerHost)
    {
        // A page that rebinds its own domain to this machine still sends that domain as the host.
        var host = request.Host.Host;
        if (host is not ("127.0.0.1" or "localhost" or "[::1]")
            && !host.Equals(containerHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Browsers name the page that sends a request; only the API's own pages may.
        var origin = request.Headers.Origin;
        return StringValues.IsNullOrEmpty(origin)
               || string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }
}
