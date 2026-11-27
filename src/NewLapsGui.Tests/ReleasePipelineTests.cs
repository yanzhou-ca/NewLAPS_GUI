using System.Diagnostics;
using System.IO;
using Xunit;

namespace NewLapsGui.Tests;

public sealed class ReleasePipelineTests
{
    [Theory]
    [InlineData("-VerifyPipelineLock")]
    [InlineData("-VerifyReleaseRules")]
    public async Task PackageRelease_VerificationMode_Passes(string verificationMode)
    {
        string script = LocateRepositoryFile("package-release.ps1");
        string mutexRepository = Path.Combine(Path.GetTempPath(), "NewLapsGuiReleaseLockTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mutexRepository);
        var startInfo = new ProcessStartInfo(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" " + verificationMode
                + " -MutexRepositoryPath \"" + mutexRepository + "\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the release verification script.");
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            bool exited = await Task.Run(() => process.WaitForExit(30_000));
            Assert.True(exited, "Release verification did not finish within 30 seconds.");
            string output = await stdout;
            string error = await stderr;

            Assert.True(process.ExitCode == 0, $"Release verification exited {process.ExitCode}.\n{output}\n{error}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await Task.Run(() => process.WaitForExit(5000));
            }

            Directory.Delete(mutexRepository, recursive: true);
        }
    }

    private static string LocateRepositoryFile(string fileName)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "NewLapsGui.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, fileName);
    }
}
