using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SeaShell;
using SeaShell.Installer;
using SeaShell.Protocol;

namespace SeaShell.Bootstrapper;

/// <summary>
/// Take down everything that could hold handles or keep running against the
/// target, in escalating order: polite IPC stop, Task Scheduler end, kill of
/// what still runs from the target's directory. Every step is scoped to the install
/// TARGET — an elevated SYSTEM pass must never end or kill the invoking
/// admin's daemons, and vice versa.
/// </summary>
internal static class InstanceStopper
{
	public static async Task StopAsync(InstallTarget target)
	{
		// 1. Graceful stop via IPC on every live SeaShell pipe for the TARGET
		//    identity (covers any version — legacy or new — that still holds a
		//    pipe). Matches both the SID token and the pre-0.6.0 username token,
		//    so upgrading over an old install stops its daemons too. For the
		//    SYSTEM target this works against 0.6.0+ daemons (Administrators ACE
		//    on the pipe); older SYSTEM daemons fall through to steps 2/3.
		foreach (var ep in TransportEndpoint.EnumerateAllSeashellEndpoints())
		{
			if (ep.IsElevator) continue; // elevator accepts spawn requests, not StopRequest
			if (!target.Identity.Matches(ep.Identity)) continue;
			await DaemonIpc.StopAsync(ep.Address);
		}

		// 2. Ask Task Scheduler to end any registered daemon/elevator tasks for
		//    the target (catches task-scheduler-launched daemons that aren't
		//    currently holding the IPC pipe open, and elevators where IPC stop
		//    isn't the right signal). "({DisplayName})" matches pre-0.6.0 names
		//    too, including "(SYSTEM)".
		if (target.IsWindows)
		{
			foreach (var path in TaskQuery.EnumerateFolder().ToList())
			{
				if (!SeaShellTaskNames.MatchesTarget(path, target.DisplayName)) continue;
				TaskQuery.End(path);
			}
		}

		// A daemon acknowledges the stop request first and then winds down: it cleans up
		// its socket and flushes its log. Give it that time before step 3.
		var asked = Stopwatch.StartNew();
		while (asked.Elapsed < TimeSpan.FromSeconds(3)
			&& InstalledProcesses.Find(target.DataDir, InstalledProcesses.Daemon, InstalledProcesses.Elevator).Any())
			await Task.Delay(100);

		// 3. Kill what is left of the target's own daemons and elevators: hung ones
		//    that ignore IPC, or whose task is gone. Only processes that run from the
		//    target's data directory: other accounts have daemons of the same name.
		foreach (var process in InstalledProcesses.Kill(target.DataDir, InstalledProcesses.Daemon, InstalledProcesses.Elevator))
			Console.WriteLine($"  Ended {process}: it did not stop when asked");

		// 4. Brief pause so Windows releases file locks before cleanup.
		await Task.Delay(500);
	}

	/// <summary>
	/// Stop the daemon and elevator of one version directory, whatever they are doing.
	/// Nothing outside that directory is touched.
	/// </summary>
	public static async Task StopVersionAsync(SeaShellIdentity identity, string versionDir)
	{
		if (VersionDiscovery.ParseVersionDir(Path.GetFileName(versionDir)) is { } version)
			await VersionInUse.StopDaemonsAsync(identity, version, versionDir);

		// The elevator has no stop request of its own; the task engine ends an elevated one
		if (MarkerFile.Read(versionDir, MarkerFile.ElevatorTask) is { Length: > 0 } elevatorTask)
			TaskQuery.End(elevatorTask);

		if (!Running(versionDir)) return;
		if (!await GoneAsync(versionDir, TimeSpan.FromSeconds(3)))
		{
			// The only way to end a hung SYSTEM daemon: an administrator can't kill it
			if (MarkerFile.Read(versionDir, MarkerFile.DaemonTask) is { Length: > 0 } daemonTask && TaskQuery.End(daemonTask))
				await GoneAsync(versionDir, TimeSpan.FromSeconds(2));
			foreach (var process in InstalledProcesses.Kill(versionDir, InstalledProcesses.Daemon, InstalledProcesses.Elevator))
				Console.WriteLine($"  Ended {process}: it did not stop when asked");
		}
		// Windows keeps the files of a process locked for a moment after it is gone
		if (OperatingSystem.IsWindows()) await Task.Delay(500);
	}

	private static bool Running(string versionDir) =>
		InstalledProcesses.Find(versionDir, InstalledProcesses.Daemon, InstalledProcesses.Elevator).Any();

	private static async Task<bool> GoneAsync(string versionDir, TimeSpan budget)
	{
		var waited = Stopwatch.StartNew();
		while (Running(versionDir))
		{
			if (waited.Elapsed > budget) return false;
			await Task.Delay(100);
		}
		return true;
	}
}
