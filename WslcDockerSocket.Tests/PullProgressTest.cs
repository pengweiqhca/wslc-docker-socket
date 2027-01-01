using WslcDockerSocket.Engine;

namespace WslcDockerSocket.Tests;

public sealed class PullProgressTest
{
    private const string Escape = "\u001b";

    [Fact]
    public void LayerLineBecomesDockerProgressWithByteCounts()
    {
        Assert.True(DockerPullProgress.TryParse(
            "881fc932939e: Downloading [==>                           ] 294.3kB/3.854MB", out var progress));

        Assert.Equal("881fc932939e", progress.Id);
        Assert.Equal("Downloading", progress.Status);
        Assert.Equal(new DockerPullProgressDetail(294_300, 3_854_000), progress.ProgressDetail);
        Assert.Equal("[==>                           ] 294.3kB/3.854MB", progress.Progress);
    }

    [Theory]
    [InlineData("881fc932939e: Pulling fs layer", "Pulling fs layer")]
    [InlineData("881fc932939e: Verifying Checksum", "Verifying Checksum")]
    [InlineData("881fc932939e: Pull complete", "Pull complete")]
    public void LayerStatusWithoutBytesStillCarriesProgressDetail(string line, string status)
    {
        Assert.True(DockerPullProgress.TryParse(line, out var progress));

        Assert.Equal(status, progress.Status);
        // Docker's CLI stops redrawing a layer's line once a message for it has no progressDetail.
        Assert.Equal(new DockerPullProgressDetail(null, null), progress.ProgressDetail);
    }

    [Theory]
    [InlineData("alpine: Pulling from library/nginx", "alpine", "Pulling from library/nginx")]
    [InlineData("0123456789ab: Pulling from library/nginx", "0123456789ab", "Pulling from library/nginx")]
    [InlineData("Digest: sha256:25a0ee", null, "Digest: sha256:25a0ee")]
    [InlineData("Status: Image is up to date for nginx:alpine", null, "Status: Image is up to date for nginx:alpine")]
    public void RepositoryAndSummaryLinesAreMessagesWithoutProgress(string line, string? id, string status)
    {
        Assert.True(DockerPullProgress.TryParse(line, out var progress));

        Assert.Equal(id, progress.Id);
        Assert.Equal(status, progress.Status);
        Assert.Null(progress.ProgressDetail);
    }

    [Theory]
    [InlineData("docker.io/library/nginx:alpine")]
    [InlineData("Error code: WSLC_E_IMAGE_NOT_FOUND")]
    [InlineData("pull access denied for nope, repository does not exist")]
    public void OtherOutputIsNotProgress(string line) => Assert.False(DockerPullProgress.TryParse(line, out _));

    [Fact]
    public void RedrawnTerminalLinesAreReportedEachTimeTheyChange()
    {
        var lines = new List<string>();
        var terminal = new VirtualTerminalLines(lines.Add);
        // The shape a pseudo console gives wslc's progress: clear, one line per layer, then redraws by position.
        var output = $"{Escape}[2J{Escape}[m{Escape}]0;wslc.exe\a{Escape}[Hlatest: Pulling from library/x{Escape}[20X\r\n"
            + $"aaaaaaaaaaaa: Waiting\r\n"
            + $"{Escape}[?25l{Escape}[2;1Haaaaaaaaaaaa: Downloading 1kB{Escape}[5X{Escape}[3;1H{Escape}[?25h"
            + $"{Escape}[?25l{Escape}[2;1Haaaaaaaaaaaa: Downloading 1kB{Escape}[3;1H{Escape}[?25h"
            + $"{Escape}[?25l{Escape}[2;1Haaaaaaaaaaaa: Pull complete{Escape}[30X{Escape}[3;1H{Escape}[?25h"
            + "Status: done\r\n";

        // A read can end anywhere, including inside an escape sequence.
        foreach (var character in output) terminal.Write([character]);
        terminal.Complete();

        Assert.Equal(
            [
                "latest: Pulling from library/x", "aaaaaaaaaaaa: Waiting", "aaaaaaaaaaaa: Downloading 1kB",
                "aaaaaaaaaaaa: Pull complete", "Status: done",
            ],
            lines);
    }

    [Theory]
    [InlineData(new[] { "wslc", "image", "pull" }, "wslc image pull")]
    [InlineData(new[] { "wslc", "a b" }, "wslc \"a b\"")]
    [InlineData(new[] { "wslc", "" }, "wslc \"\"")]
    [InlineData(new[] { "wslc", "a\" --all-tags \"b" }, "wslc \"a\\\" --all-tags \\\"b\"")]
    [InlineData(new[] { "wslc", "a b\\" }, "wslc \"a b\\\\\"")]
    public void CommandLineKeepsEveryArgumentWhole(string[] arguments, string expected) =>
        Assert.Equal(expected, PseudoConsoleProcess.BuildCommandLine(arguments));

    [Fact]
    public async Task ProgramRunsOnAPseudoConsoleAndReportsItsExitCode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var console = PseudoConsoleProcess.Start(["cmd.exe", "/c", "echo hello& exit 3"]);
        var lines = new List<string>();
        var reading = Task.Run(() =>
        {
            var terminal = new VirtualTerminalLines(lines.Add);
            var bytes = new byte[256];
            int read;
            while ((read = console.Output.Read(bytes, 0, bytes.Length)) > 0)
            {
                terminal.Write(Encoding.UTF8.GetString(bytes, 0, read));
            }

            terminal.Complete();
        }, ct);

        Assert.Equal(3, await console.Completion.WaitAsync(TimeSpan.FromSeconds(30), ct));
        await reading.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Contains("hello", lines);
    }
}
