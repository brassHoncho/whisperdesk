using System.Globalization;
using System.Numerics;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class OwnedProcessResourceWindowsSmokeTests
{
    [Fact]
    public async Task OneBenignOwnedChildUsesRealWindowsQueriesAndRetires()
    {
        Assert.True(OperatingSystem.IsWindows());
        var taskRoot = Environment.GetEnvironmentVariable("ASR_RESOURCE_EVIDENCE") ?? throw new InvalidOperationException("task_evidence_required");
        taskRoot = Path.GetFullPath(taskRoot);
        Assert.Equal("asr-resource-20260915-01", Path.GetFileName(taskRoot));
        var markerBase = Path.Combine(taskRoot, "smoke-" + Guid.NewGuid().ToString("N"));
        var ready = markerBase + ".ready"; var release = markerBase + ".release";
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(ready), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(ready)); Assert.False(File.Exists(release));
        var script = "& { param($ready,$release) $ErrorActionPreference='Stop'; " +
            "$bytes=New-Object byte[] (8*1024*1024); for($i=0;$i -lt $bytes.Length;$i+=4096){$bytes[$i]=1}; " +
            "$sum=0.0; for($i=1;$i -le 50000;$i++){$sum+=[Math]::Sqrt($i)}; " +
            "$self=[Diagnostics.Process]::GetCurrentProcess(); $self.Refresh(); " +
            "[Console]::Error.WriteLine(('{0}|{1}|{2}' -f $self.TotalProcessorTime.Ticks,$self.WorkingSet64,$self.PrivateMemorySize64)); " +
            "[IO.File]::WriteAllText($ready,'ready'); $until=[DateTime]::UtcNow.AddSeconds(10); " +
            "while(-not [IO.File]::Exists($release)){if([DateTime]::UtcNow -ge $until){exit 12};[Threading.Thread]::Sleep(10)}; exit 0 " +
            "} '" + ready.Replace("'", "''") + "' '" + release.Replace("'", "''") + "'";
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var capture = OwnedProcessResourceTests.NewCapture();
        var owner = WindowsOwnedProcess.Create(new(executable, ["-NoProfile", "-NonInteractive", "-Command", script]) { ResourceCapture = capture });
        OwnedProcessResourceObservation? snapshot = null; var retired = false;
        try
        {
            Assert.Equal(OwnedProcessStartStatus.Started, (await owner.StartAsync().WaitAsync(TimeSpan.FromSeconds(5))).Status);
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!File.Exists(ready) && DateTime.UtcNow < deadline && !owner.ParentExit.IsCompleted) await Task.Delay(10);
            Assert.True(File.Exists(ready), "Synthetic child did not reach its bounded ready handshake.");
            Assert.False(owner.ParentExit.IsCompleted);
            capture.Capture(ResourceBoundary.BeforeStart, owner);
            await File.WriteAllTextAsync(release, "release");
            var result = await owner.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            retired = true; Assert.Equal(0, result.ExitCode); Assert.Equal(OwnedProcessFault.None, owner.Fault);
            snapshot = capture.Freeze();
            var created = snapshot.CreatedSuspended!; var live = snapshot.BeforeStart!; var final = snapshot.ExitObserved!;
            Assert.NotNull(snapshot.ProcessGeneration); Assert.Equal("ok", created.Cpu.Status); Assert.Equal("ok", live.Cpu.Status); Assert.Equal("ok", live.Memory.Status); Assert.Equal("ok", final.Cpu.Status);
            foreach (var cpu in new[] { created.Cpu, live.Cpu, final.Cpu }) Assert.True(cpu.EndTicks >= cpu.BeginTicks);
            Assert.True(live.Memory.EndTicks >= live.Memory.BeginTicks);
            Assert.True(live.Memory.WorkingSetBytes > 0); Assert.True(live.Memory.PrivateCommitBytes > 0); Assert.True(live.Memory.PeakWorkingSetBytes >= live.Memory.WorkingSetBytes);
            Assert.True(final.Cpu.Kernel100ns >= live.Cpu.Kernel100ns); Assert.True(final.Cpu.User100ns >= live.Cpu.User100ns);
            Assert.True(live.Cpu.Kernel100ns >= created.Cpu.Kernel100ns); Assert.True(live.Cpu.User100ns >= created.Cpu.User100ns);
            var reference = result.StandardError.Trim().Split('|'); Assert.Equal(3, reference.Length);
            var referenceCpu = ulong.Parse(reference[0], CultureInfo.InvariantCulture); var referenceWorking = ulong.Parse(reference[1], CultureInfo.InvariantCulture); var referencePrivate = ulong.Parse(reference[2], CultureInfo.InvariantCulture);
            Assert.True(referenceWorking > 0); Assert.True(referencePrivate > 0);
            var finalCpu = (BigInteger)final.Cpu.Kernel100ns!.Value + final.Cpu.User100ns!.Value;
            Assert.True(finalCpu > 0); Assert.True(finalCpu >= referenceCpu);
            Assert.Contains(final.Memory.Status, new[] { "ok", "query_failed" });
            owner.SampleResources(capture, ResourceBoundary.Settled); Assert.Same(snapshot, capture.Freeze()); Assert.Null(snapshot.Settled);
            var afterRetirement = OwnedProcessResourceTests.NewCapture(); owner.BeginResourceSession(afterRetirement); afterRetirement.Capture(ResourceBoundary.Settled, owner);
            var unavailable = afterRetirement.Freeze(); Assert.Equal(snapshot.ProcessGeneration, unavailable.ProcessGeneration); Assert.Equal("handle_unavailable", unavailable.Settled!.Cpu.Status);
            await File.WriteAllTextAsync(markerBase + ".json", JsonSerializer.Serialize(new
            {
                label = "real_windows_owned_api_smoke_not_asr_performance", observation = snapshot,
                executable, arguments = new[] { "-NoProfile", "-NonInteractive", "-Command", script }, working_directory = Environment.CurrentDirectory,
                child_pid = owner.ProcessId, child_handshake_deadline_ms = 10000, exit_code = result.ExitCode,
                cleanup = "normal_exit_then_confirmed_owned_retirement",
                child_reference_cpu_100ns = referenceCpu, child_reference_working_set_bytes = referenceWorking,
                child_reference_private_commit_bytes = referencePrivate,
                separate_point_working_set_difference_bytes = ((BigInteger)live.Memory.WorkingSetBytes!.Value - referenceWorking).ToString(CultureInfo.InvariantCulture),
                retirement_confirmed = owner.RetirementConfirmed.IsCompletedSuccessfully, streams_settled = owner.Completion.IsCompletedSuccessfully
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
        }
        finally
        {
            // Exact task-owned markers only. An uncertain owner remains rooted by its existing retention mechanism.
            if (!retired)
            {
                var stop = owner.StopAsync();
                try { await stop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                retired = owner.RetirementConfirmed.IsCompletedSuccessfully;
            }
            if (retired) { File.Delete(ready); File.Delete(release); }
            Assert.True(retired, "Synthetic owned-child retirement unconfirmed; ownership and markers retained.");
        }
    }
}
