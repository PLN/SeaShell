using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SeaShell.Protocol;

namespace SeaShell.Installer;

/// <summary>
/// Whether a superseded version still works for someone. The installer and the daemon's
/// hourly sweep stop its daemon only when it doesn't.
/// </summary>
public static class VersionInUse
{
	/// <summary>
	/// Why this version can't be stopped, or null. Its daemon may only go when it says that it
	/// has no sessions; one that doesn't answer may have them (Linux has a daemon per runtime
	/// directory, and only the last one is in the marker).
	/// </summary>
	public static Task<string?> FindAsync(SeaShellIdentity identity, Version version, string dir) =>
		FindAsync(identity, version, dir, new List<string>());

	// idle: receives the addresses of the daemons that proved to be from this directory
	private static async Task<string?> FindAsync(SeaShellIdentity identity, Version version, string dir, List<string> idle)
	{
		// Also covers a restarting //sea_elevate script, which has no session in between
		if (InstalledProcesses.Find(dir, InstalledProcesses.Launchers).Select(p => p.Pid).ToList() is { Count: > 0 } launchers)
			return $"sea, pid {string.Join(", ", launchers.Distinct())}";

		var daemons = InstalledProcesses.Find(dir, InstalledProcesses.Daemon).Select(p => p.Pid).ToHashSet();
		if (daemons.Count == 0) return null;
		foreach (var address in Addresses(identity, version, dir))
		{
			if (await DaemonIpc.PingAsync(address) is not { } ping || !daemons.Contains(ping.Pid)) continue;
			if (ping.ActiveScripts > 0) return $"{ping.ActiveScripts} active";
			daemons.Remove(ping.Pid);
			idle.Add(address);
		}
		return daemons.Count == 0 ? null : $"no answer from its daemon, pid {string.Join(", ", daemons)}";
	}

	/// <summary>
	/// Stop the daemons of a version that is not in use, and wait briefly for them to go.
	/// Returns why they were left running, or null.
	/// </summary>
	public static async Task<string?> StopIdleDaemonsAsync(SeaShellIdentity identity, Version version, string dir)
	{
		var idle = new List<string>();
		if (await FindAsync(identity, version, dir, idle) is { } reason) return reason;
		foreach (var address in idle)
			await DaemonIpc.StopAsync(address, timeoutMs: 2000);

		var asked = Stopwatch.StartNew();
		while (InstalledProcesses.Find(dir, InstalledProcesses.Daemon).Any())
		{
			if (asked.Elapsed > TimeSpan.FromSeconds(5)) return "its daemon is still stopping";
			await Task.Delay(100);
		}
		return null;
	}

	/// <summary>
	/// Ask the daemons that run from this directory to stop, with or without sessions. One that
	/// does not answer is left to the caller.
	/// </summary>
	public static Task StopDaemonsAsync(SeaShellIdentity identity, Version version, string dir)
	{
		var daemons = InstalledProcesses.Find(dir, InstalledProcesses.Daemon).Select(p => p.Pid).ToHashSet();
		if (daemons.Count == 0) return Task.CompletedTask;
		return Task.WhenAll(Addresses(identity, version, dir).Select(async address =>
		{
			if (await DaemonIpc.PingAsync(address) is { } ping && daemons.Contains(ping.Pid))
				await DaemonIpc.StopAsync(address);
		}));
	}

	private static List<string> Addresses(SeaShellIdentity identity, Version version, string dir)
	{
		var addresses = TransportEndpoint.EnumerateAllSeashellEndpoints()
			.Where(e => !e.IsElevator && e.Version == version.ToString() && identity.Matches(e.Identity))
			.Select(e => e.Address)
			.Append(MarkerFile.Read(dir, MarkerFile.DaemonPipe) ?? "");
		if (!OperatingSystem.IsWindows())
		{
			// A daemon of a login session and one of a cron job or service, wherever we run
			var socket = Path.GetFileName(TransportEndpoint.GetDaemonAddress(identity.Token, version.ToString()));
			addresses = addresses.Append(Path.Combine($"/run/user/{identity.Token}", socket)).Append(Path.Combine("/tmp", socket));
		}
		return addresses.Where(a => a.Length > 0).Distinct().ToList();
	}
}
