using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

[Trait("Category", "Integration")]
public sealed class WindowsJobObjectTests
{
    [Theory]
    [InlineData(4, 44, 68, 16, 112)]
    [InlineData(8, 64, 104, 24, 144)]
    public void JobObjectInformation_HasExpectedNativeSize(
        int pointerSize, int basicSize, int startupSize, int processSize, int extendedSize)
    {
        if (pointerSize != IntPtr.Size)
        {
            return;
        }

        Assert.Equal(startupSize, Marshal.SizeOf<WindowsLapsProcessRunner.STARTUPINFOW>());
        Assert.Equal(processSize, Marshal.SizeOf<WindowsLapsProcessRunner.PROCESS_INFORMATION>());
        Assert.Equal(basicSize, Marshal.SizeOf<WindowsJobObject.JOBOBJECT_BASIC_LIMIT_INFORMATION>());
        Assert.Equal(48, Marshal.SizeOf<WindowsJobObject.IO_COUNTERS>());
        Assert.Equal(extendedSize, Marshal.SizeOf<WindowsJobObject.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    [Fact]
    public async Task Dispose_KillsAssignedProcessAndItsChild()
    {
        string powerShellPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(powerShellPath)
        {
            Arguments = "-NoProfile -NonInteractive -Command \"" +
                "[Console]::Out.WriteLine('READY'); [Console]::In.ReadLine(); " +
                "$child = Start-Process -FilePath $env:ComSpec -ArgumentList '/c ping -n 30 127.0.0.1 > nul' -PassThru -WindowStyle Hidden; " +
                "[Console]::Out.WriteLine([string]::Concat($PID, ' ', $child.Id, ' ', (Get-Process -Id $child.Id).StartTime.ToUniversalTime().Ticks)); Start-Sleep -Seconds 30\"",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = startInfo };
        using var job = new WindowsJobObject();
        Process? child = null;
        try
        {
            Assert.True(process.Start());
            job.AssignProcess(process.SafeHandle.DangerousGetHandle());

            Task<string> readyTask = process.StandardOutput.ReadLineAsync();
            Task completed = await Task.WhenAny(readyTask, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(readyTask, completed);
            Assert.Equal("READY", await readyTask);

            process.StandardInput.WriteLine("go");
            process.StandardInput.Flush();
            int parentId = 0;
            int childId = 0;
            long childStartTicks = 0;
            for (int attempt = 0; attempt < 5 && childId == 0; attempt++)
            {
                Task<string> pidsTask = process.StandardOutput.ReadLineAsync();
                completed = await Task.WhenAny(pidsTask, Task.Delay(TimeSpan.FromSeconds(10)));
                Assert.Same(pidsTask, completed);
                string pidLine = await pidsTask;
                // The PowerShell host can echo redirected input ("go") to stdout. Ignore it and
                // read the next line, which is the parent/child PID pair emitted by the script.
                string[] pids = pidLine.Split(new[] { ' ', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (pids.Length == 3
                    && int.TryParse(pids[0], out parentId)
                    && int.TryParse(pids[1], out childId)
                    && long.TryParse(pids[2], out childStartTicks))
                {
                    break;
                }
            }

            Assert.NotEqual(0, childId);
            Assert.Equal(process.Id, parentId);
            child = FindProcess(childId, childStartTicks);

            job.Dispose();

            Assert.True(process.WaitForExit(5000), "The PowerShell parent survived Job Object cleanup.");
            Assert.True(child is null || child.WaitForExit(5000), "The child survived Job Object cleanup.");
        }
        finally
        {
            job.Dispose();
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (Exception)
            {
                // The process can exit between the check and Kill().
            }

            try
            {
                if (child is not null && !child.HasExited)
                {
                    child.Kill();
                }
            }
            catch (Exception)
            {
                // Best-effort cleanup if an assertion failed before Job Object termination.
            }

            child?.Dispose();
        }
    }

    private static Process? FindProcess(int processId, long expectedStartTicks)
    {
        try
        {
            Process process = Process.GetProcessById(processId);
            bool matches;
            try
            {
                matches = process.StartTime.ToUniversalTime().Ticks == expectedStartTicks;
            }
            catch
            {
                process.Dispose();
                throw;
            }

            if (!matches)
            {
                process.Dispose();
            }

            return matches ? process : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
