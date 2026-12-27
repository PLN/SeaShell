using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SeaShell.Installer;
using SeaShell.Protocol;

namespace SeaShell.Invoker;

/// <summary>
/// Ensures a SeaShell daemon is running for the current user.
/// Used by ScriptInvoker before compilation requests.
/// </summary>
public static class DaemonLauncher
{
	/// <summary>
	/// Check if a daemon is running. If not, start one and wait for it to become available.
	/// Returns the resolved daemon address on success, or null on failure.
	/// The returned address may differ from the input if a compatible higher-version
	/// daemon is already running.
	/// </summary>
	public static Task<string?> EnsureRunningAsync(
		string? daemonAddress = null,
		Action<string>? log = null,
		Action<string>? verboseLog = null,
		CancellationToken ct = default)
	{
		var viaTask = false;
		return EnsureRunningAsync(daemonAddress,
			() => (viaTask = DaemonTasks.TryRunDaemonTask()) ? 0 : DaemonManager.StartDaemonProcess(log, verboseLog),
			verboseLog, ct,
			startProcess: () => viaTask ? DaemonManager.StartDaemonProcess(log, verboseLog) : 0);
	}

	// startDaemon: starts a daemon, 0 on success. A cancelled call never gets there.
	// startProcess: the same without its scheduled task, when that didn't start one.
	internal static async Task<string?> EnsureRunningAsync(
		string? daemonAddress, Func<int> startDaemon, Action<string>? verboseLog, CancellationToken ct,
		Func<int>? startProcess = null)
	{
		var requestedVersion = TransportEndpoint.CurrentVersion;
		daemonAddress ??= TransportEndpoint.GetDaemonAddress(
			TransportEndpoint.CurrentUserIdentity, requestedVersion);

		// 1. Probe our exact version's address
		if (await TransportClient.ProbeAsync(daemonAddress, ct))
			return daemonAddress;

		// 2. Exact-version probe failed — check for compatible running daemon
		//    (enumerate live pipes/sockets, not manifest)
		var identity = TransportEndpoint.CurrentUserIdentity;
		var requested = Version.Parse(requestedVersion);
		var endpoints = TransportEndpoint.EnumerateDaemonEndpoints(identity);
		foreach (var (version, address) in endpoints)
		{
			if (!Version.TryParse(version, out var v) || v <= requested)
				continue; // only accept strictly newer

			if (await TransportClient.ProbeAsync(address, ct))
			{
				verboseLog?.Invoke($"found compatible daemon at {address}");
				return address;
			}
		}

		// 3. No daemon found anywhere — cold start, unless the caller has given up meanwhile
		ct.ThrowIfCancellationRequested();
		if (startDaemon() != 0)
			return null;

		return await PollForDaemonAsync(daemonAddress, requestedVersion, startProcess, ct);
	}

	/// <summary>Check if a daemon is currently running.</summary>
	public static async Task<bool> IsRunningAsync(
		string? daemonAddress = null,
		CancellationToken ct = default)
	{
		daemonAddress ??= TransportEndpoint.GetDaemonAddress(TransportEndpoint.CurrentUserIdentity, TransportEndpoint.CurrentVersion);
		return await TransportClient.ProbeAsync(daemonAddress, ct);
	}

	// A cold start takes a few hundred ms, but far longer on a machine that is still
	// booting or under load.
	private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(25);

	// Task Scheduler starts a process within a second, or not at all
	private static readonly TimeSpan TaskStartTimeout = TimeSpan.FromSeconds(5);

	/// <summary>
	/// Poll for a daemon to become available after StartDaemon.
	/// Checks the primary address and all compatible higher-version addresses
	/// on each iteration (a probe where nothing listens fails at once).
	/// </summary>
	private static async Task<string?> PollForDaemonAsync(
		string primaryAddress, string requestedVersion, Func<int>? startProcess, CancellationToken ct)
	{
		var identity = TransportEndpoint.CurrentUserIdentity;
		var requested = Version.Parse(requestedVersion);

		var waited = Stopwatch.StartNew();
		while (waited.Elapsed < StartTimeout)
		{
			await Task.Delay(50, ct);

			if (await TransportClient.ProbeAsync(primaryAddress, ct))
				return primaryAddress;

			// Also check compatible higher-version daemons
			foreach (var (version, address) in TransportEndpoint.EnumerateDaemonEndpoints(identity))
			{
				if (!Version.TryParse(version, out var v) || v <= requested)
					continue;
				if (await TransportClient.ProbeAsync(address, ct))
					return address;
			}

			if (startProcess != null && OperatingSystem.IsWindows() && waited.Elapsed > TaskStartTimeout)
			{
				if (!InstalledProcesses.Find(SeaShellPaths.VersionDirIn(SeaShellPaths.DataDir, requestedVersion), InstalledProcesses.Daemon).Any())
					startProcess();
				startProcess = null;
			}
		}

		return null;
	}
}
