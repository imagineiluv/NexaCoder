using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NexaSwarmer.Core;
using Xunit;
namespace NexaSwarmer.Tests
{
    public sealed class OwnedProcessTests
    {
        [Fact]
        public void ChildEnvironmentDoesNotInheritUnknownSecrets()
        {
            const string secret = "SWARM_TEST_UNRECOGNIZED_SECRET";
            var previous = Environment.GetEnvironmentVariable(secret);
            try
            {
                Environment.SetEnvironmentVariable(secret, "synthetic-test-value");
                var source = OwnedProcess.RestrictedEnvironment();
                Assert.False(source.ContainsKey(secret));
                Assert.True(source.ContainsKey("SystemRoot"));
                Assert.True(OwnedProcess.IsReservedEnvironmentName("PaTh"));
                Assert.False(OwnedProcess.RestrictedEnvironment(new[] {"PATH"}).ContainsKey("Path"));
                var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
                using var owner = OwnedProcess.Start(shell, new[] {"-NoProfile", "-Command", "if (Test-Path Env:SWARM_TEST_UNRECOGNIZED_SECRET) { exit 19 } else { exit 0 }"}, Path.GetTempPath(), source, false);
                Assert.True(owner.Process.WaitForExit(10000));
                Assert.Equal(0, owner.Process.ExitCode);
            }
            finally { Environment.SetEnvironmentVariable(secret, previous); }
        }

        [Fact]
        public void CapturesOutputAndStopsOnlyOwnedDescendants()
        {
            var root = Path.Combine(Path.GetTempPath(), "swarm-owned-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var script = "$c=Start-Process -FilePath '" + shell + "' -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 60' -WindowStyle Hidden -PassThru; $c.Id | Set-Content child.txt; Write-Output ready; Start-Sleep -Seconds 60";
            using var independent = OwnedProcess.Start(shell, new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 60" }, root, OwnedProcess.RestrictedEnvironment(), false);
            int pid;
            using (var owner = OwnedProcess.Start(shell, new[] { "-NoProfile", "-Command", script }, root, OwnedProcess.RestrictedEnvironment(), true))
            {
                var line = owner.StandardOutput!.ReadLineAsync();
                Assert.True(line.Wait(15000));
                Assert.Equal("ready", line.Result);
                pid = int.Parse(File.ReadAllText(Path.Combine(root, "child.txt")).Trim());
                using var descendant = Process.GetProcessById(pid);
                Assert.False(descendant.HasExited);
                owner.StopAndWait(TimeSpan.FromSeconds(5));
                Assert.True(descendant.WaitForExit(5000));
                Assert.False(independent.Process.HasExited);
            }
        }
        [Fact]
        public void PreResumeFailureNeverRunsTarget()
        {
            var root = Path.Combine(Path.GetTempPath(), "swarm-pre-resume-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            Assert.Throws<IOException>(() => OwnedProcess.Start(shell, new[] { "-NoProfile", "-Command", "Set-Content marker.txt unexpected" }, root, OwnedProcess.RestrictedEnvironment(), false, _ => throw new IOException("synthetic marker failure")));
            Thread.Sleep(250);
            Assert.False(File.Exists(Path.Combine(root, "marker.txt")));
        }
        [Fact]
        public void ClosingJobStopsTreeEvenIfRootHasExited()
        {
            var root = Path.Combine(Path.GetTempPath(), "swarm-root-exit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var script = "$c=Start-Process -FilePath '" + shell + "' -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 60' -WindowStyle Hidden -PassThru; $c.Id | Set-Content child.txt";
            int pid;
            using (var owner = OwnedProcess.Start(shell, new[] {"-NoProfile", "-Command", script}, root, OwnedProcess.RestrictedEnvironment(), false))
            {
                Assert.True(owner.Process.WaitForExit(15000));
                pid = int.Parse(File.ReadAllText(Path.Combine(root, "child.txt")).Trim());
                using var descendant = Process.GetProcessById(pid);
                Assert.False(descendant.HasExited);
                owner.Dispose();
                Assert.True(descendant.WaitForExit(5000));
            }
        }
        [Fact]
        public void FastExitCodeRemainsObservable()
        {
            var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            using var owner = OwnedProcess.Start(shell, new[] { "-NoProfile", "-Command", "exit 17" }, Path.GetTempPath(), OwnedProcess.RestrictedEnvironment(), false);
            Thread.Sleep(300);
            Assert.True(owner.Process.WaitForExit(5000));
            Assert.Equal(17, owner.Process.ExitCode);
        }
    }
}
