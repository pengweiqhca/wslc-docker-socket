namespace WslcDockerSocket.Engine;

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

/// <summary>
/// One message of Docker's image pull stream, read from a line wslc draws while pulling.
/// </summary>
internal sealed partial record DockerPullProgress(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Id = null,
    [property: JsonPropertyName("progressDetail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DockerPullProgressDetail? ProgressDetail = null,
    [property: JsonPropertyName("progress"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Progress = null)
{
    /// <summary>Returns false for a line that is not progress, such as an error message.</summary>
    public static bool TryParse(string line, [NotNullWhen(true)] out DockerPullProgress? progress)
    {
        // Checked before the layer shape because a tag can look like a layer id.
        if (RepositoryLine().Match(line) is { Success: true } repository)
        {
            progress = new DockerPullProgress(repository.Groups["status"].Value, repository.Groups["id"].Value);
            return true;
        }

        if (LayerLine().Match(line) is { Success: true } layer)
        {
            // Docker's CLI only keeps redrawing a layer's line while its messages carry progressDetail, even empty.
            progress = new DockerPullProgress(layer.Groups["status"].Value, layer.Groups["id"].Value,
                new DockerPullProgressDetail(ReadBytes(layer.Groups["current"]), ReadBytes(layer.Groups["total"])),
                layer.Groups["progress"] is { Success: true } bar ? bar.Value : null);
            return true;
        }

        progress = SummaryLine().IsMatch(line) ? new DockerPullProgress(line) : null;
        return progress is not null;
    }

    private static long? ReadBytes(Group size) =>
        size.Success && WslcNativeFormat.TryParseHumanizedSize(size.Value, out var bytes) ? bytes : null;

    [GeneratedRegex(@"^(?<id>\S+): (?<status>Pulling from \S+)$")]
    private static partial Regex RepositoryLine();

    // "<id>: Downloading [===>      ] 1.5MB/3.8MB"; the bar, the total, or all of it can be absent.
    [GeneratedRegex(@"^(?<id>[0-9a-f]{12}): (?<status>[^\[]+?)(?: (?<progress>(?:\[[=> ]*\] )?(?<current>\d+(?:\.\d+)?[kKMGTP]?i?B)(?:/(?<total>\d+(?:\.\d+)?[kKMGTP]?i?B))?))?$")]
    private static partial Regex LayerLine();

    [GeneratedRegex("^(?:Digest|Status): ")]
    private static partial Regex SummaryLine();
}

internal sealed record DockerPullProgressDetail(
    [property: JsonPropertyName("current"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? Current,
    [property: JsonPropertyName("total"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? Total);
