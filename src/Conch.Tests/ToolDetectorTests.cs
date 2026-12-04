using System.Diagnostics;
using Conch.Services;
using Conch.Utilities;
using Xunit;

namespace Conch.Tests;

public class ToolDetectorTests
{
    [Fact]
    public void TheBatchReportsWhatItFindsByIndex()
    {
        var bash = FindBash();
        if (bash == null)
        {
            return; // No shell to run it in; the script itself is what is under test.
        }

        var output = Run(bash, ToolDetector.BuildBatchScript(
        [
            new("sh", null),                                   // 0: on PATH
            new("conch-no-such-command", null),                // 1: not
            new("ignored", "true"),                            // 2: detect succeeds
            new("ignored", "false"),                           // 3: detect fails
            new("ignored", "test \"it's\" = 'it'\\''s'"),    // 4: quotes survive
            new("it's not; there", null),                      // 5: a command with shell syntax is only a name
        ]));

        Assert.Equal(new[] { "0", "2", "4" }, output.Order());
    }

    [Fact]
    public void ADetectScriptCannotReadTheBatchsInput()
    {
        var bash = FindBash();
        if (bash == null)
        {
            return;
        }

        // A script that reads its input gets end-of-file, rather than the rest of the batch.
        var output = Run(bash, ToolDetector.BuildBatchScript([new("ignored", "! read line"), new("sh", null)]));

        Assert.Equal(new[] { "0", "1" }, output.Order());
    }

    [Fact]
    public void UnderWslTheWindowsDirectoriesAreLeftOffPath()
    {
        var bash = FindBash();
        if (bash == null)
        {
            return;
        }

        // The detect script sees PATH as the batch left it: no /mnt/ directory, the rest in order.
        var script = "PATH=/mnt/c/Windows:/usr/bin:/mnt/c/npm:/bin\n" + ToolDetector.BuildBatchScript(
            [new("ignored", "test \"$PATH\" = /usr/bin:/bin")], linuxPathOnly: true);

        Assert.Equal(new[] { "0" }, Run(bash, script));
    }

    /// <summary>Git Bash on Windows, /bin/bash elsewhere; null where there is none.</summary>
    private static string? FindBash()
    {
        if (!OperatingSystem.IsWindows())
        {
            return File.Exists("/bin/bash") ? "/bin/bash" : null;
        }

        var gitBash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        return File.Exists(gitBash) ? gitBash : null;
    }

    private static IEnumerable<string> Run(string bash, string script)
    {
        using var process = Process.Start(BackgroundProcess.StartInfo(bash, ["-c", script]))!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30_000));
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
