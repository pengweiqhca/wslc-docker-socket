namespace WslcDockerSocket.Engine;

using System.Text.Json;
using Api;

/// <summary>
/// Queries resources in the unqualified WSLC CLI scope.
/// </summary>
internal sealed class WslcCliResourceCatalog(IWslcCommandRunner runner)
{
    public async Task<IReadOnlyList<JsonElement>> ListAndInspectAsync(string resource, CancellationToken ct)
    {
        var resources = await ListAsync(resource, ct).ConfigureAwait(false);
        var inspected = new List<JsonElement>(resources.Count);
        foreach (var resourceItem in resources)
        {
            inspected.Add(await InspectAsync(resource, resourceItem, ct).ConfigureAwait(false));
        }

        return inspected;
    }

    public async Task<JsonElement> InspectAsync(string resource, string idOrName, CancellationToken ct)
    {
        var match = await ResolveAsync(resource, idOrName, ct).ConfigureAwait(false);
        return await InspectAsync(resource, match, ct).ConfigureAwait(false);
    }

    /// <summary>Removes a volume or network, resolving it first so Docker's 404 and 409 semantics are preserved.</summary>
    public async Task RemoveAsync(string resource, string idOrName, CancellationToken ct)
    {
        var match = await ResolveAsync(resource, idOrName, ct).ConfigureAwait(false);
        await RunAsync([resource, "remove", match.Name], ct).ConfigureAwait(false);
    }

    /// <summary>The ids of all networks by name.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ReadNetworkIdsAsync(CancellationToken ct) =>
        (await ListAsync("network", ct).ConfigureAwait(false)).ToDictionary(item => item.Name, item => item.Id);

    /// <summary>
    /// Finds a resource by its exact name or, for a network, by the start of its id. A name is never matched by a
    /// prefix: removing "data_old" must not remove "data".
    /// </summary>
    private async Task<WslcCatalogResource> ResolveAsync(string resource, string idOrName, CancellationToken ct)
    {
        var all = await ListAsync(resource, ct).ConfigureAwait(false);
        var matches = all.Where(candidate => candidate.Name.Equals(idOrName, StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0 && resource == "network" && idOrName.Length > 0)
        {
            matches = [.. all.Where(candidate => candidate.Id.StartsWith(idOrName, StringComparison.OrdinalIgnoreCase))];
        }

        return matches.Length switch
        {
            0 => throw new DockerApiException(StatusCodes.Status404NotFound, $"No such {resource}: {idOrName}"),
            1 => matches[0],
            _ => throw new DockerApiException(StatusCodes.Status409Conflict,
                $"{resource} identifier '{idOrName}' is ambiguous."),
        };
    }

    private async Task<IReadOnlyList<WslcCatalogResource>> ListAsync(string resource, CancellationToken ct)
    {
        // Network ids are matched and reported in full; wslc shortens them otherwise.
        string[] options = resource == "network" ? ["--no-trunc"] : [];
        var result = await RunAsync([resource, "list", "--format", "json", .. options], ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return [];
        }

        var resources = new List<WslcCatalogResource>();
        foreach (var line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new DockerApiException(StatusCodes.Status500InternalServerError,
                    $"WSLC returned an invalid {resource} list response.");
            }

            var name = GetString(document.RootElement, "Name");
            var id = GetString(document.RootElement, "Id") ?? GetString(document.RootElement, "ID") ?? name;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(id))
            {
                resources.Add(new WslcCatalogResource(id, name));
            }
        }

        return resources;
    }

    private async Task<JsonElement> InspectAsync(string resource, WslcCatalogResource item, CancellationToken ct)
    {
        var result = await RunAsync([resource, "inspect", item.Name, "--format", "json"], ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(result.StandardOutput);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() != 1)
        {
            throw new DockerApiException(StatusCodes.Status500InternalServerError,
                $"WSLC returned an invalid inspect response for {resource} {item.Name}.");
        }

        return document.RootElement[0].Clone();
    }

    private async Task<WslcCommandResult> RunAsync(IReadOnlyList<string> command, CancellationToken ct)
    {
        var result = await runner.RunAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            throw new DockerApiException(StatusCodes.Status500InternalServerError,
                $"wslc {string.Join(' ', command)} failed: {detail.Trim()}");
        }

        return result;
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal readonly record struct WslcCatalogResource(string Id, string Name);
