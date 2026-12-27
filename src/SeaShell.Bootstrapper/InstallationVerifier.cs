using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SeaShell;
using SeaShell.Installer;
using SeaShell.Ipc;
using SeaShell.Protocol;

namespace SeaShell.Bootstrapper;

/// <summary>
/// The checks of an install. Before the switch (<see cref="CheckStaged"/> and
/// <see cref="DaemonLiveAsync"/>): the files are complete, the sea binary reports our
/// version, and the daemon answers. After it (<see cref="VerifyAsync"/>): the junction
/// points where we expect, and tasks, links and file associations are wired up.
///
/// Each check collects its inputs and reports; the pass/fail decision itself
/// lives in <see cref="VerificationRules"/>.
/// </summary>
internal sealed class InstallationVerifier
{
	private readonly InstallTarget _target;

	public InstallationVerifier(InstallTarget target) => _target = target;

	/// <summary>The new version in its own directory, before anything uses it.</summary>
	public bool CheckStaged(string seaPath, IReadOnlyCollection<(string Path, long Length)>? files)
	{
		Console.WriteLine("  Checking the new version...");
		if (InstallFault.At("check")) return false;

		var ok = UpdateDecision.BinariesComplete(files, relative =>
			new FileInfo(Path.Combine(_target.BinDir, relative)) is { Exists: true } info ? info.Length : null) == PartPresence.Present;
		Console.WriteLine($"    files → {(ok ? "OK" : "FAIL (missing or incomplete)")}");

		ok &= VerifyMarkerPointsToExistingFile(MarkerFile.DaemonPath, "daemon.path");
		ok &= VerifyMarkerPointsToExistingFile(MarkerFile.ElevatorPath, "elevator.path");
		ok &= VerifySeashell();

		var reported = EnvironmentProbe.RunProcess(seaPath, "--version").Trim();
		if (VerificationRules.SeaReportsVersion(reported, _target.Version))
			Console.WriteLine($"    sea --version → OK ({reported})");
		else
		{
			Console.Error.WriteLine($"    sea --version → FAIL (got {reported}, expected v{_target.Version})");
			ok = false;
		}
		return ok;
	}

	/// <param name="seaPath">The extracted <c>sea</c> launcher.</param>
	/// <param name="expectElevator">This pass registered the elevator task, so it must be there.</param>
	public async Task<bool> VerifyAsync(string seaPath, bool expectElevator)
	{
		Console.WriteLine("  Verifying installation...");
		var ok = true;

		var junctionTarget = JunctionHelper.ReadTarget(_target.CurrentDir);
		if (VerificationRules.JunctionPointsToVersion(junctionTarget, _target.VersionDir))
		{
			Console.WriteLine($"    current junction → OK (→ v{_target.Version})");
		}
		else
		{
			Console.Error.WriteLine($"    current junction → FAIL (target: {junctionTarget ?? "<missing>"})");
			ok = false;
		}

		ok &= VerifyLinks();
		ok &= await DaemonLiveAsync(_target.IsSystemTarget ? "daemon (SYSTEM)" : "daemon");

		if (_target.IsSystemTarget)
		{
			var sysDaemonState = DaemonTasks.QuerySystemDaemonTaskState();
			if (sysDaemonState != null)
				Console.WriteLine($"    daemon task (SYSTEM) → OK ({sysDaemonState})");
			else
				Console.Error.WriteLine("    daemon task (SYSTEM) → FAIL (not registered)");
			ok &= sysDaemonState != null;
			// No elevator and no file associations under SYSTEM — nothing else to check.
		}
		else if (_target.IsWindows)
		{
			var daemonState = DaemonTasks.QueryDaemonTaskState();
			if (daemonState != null)
				Console.WriteLine($"    daemon task → OK ({daemonState})");
			else
				Console.Error.WriteLine("    daemon task → FAIL (not registered)");
			ok &= daemonState != null;

			if (expectElevator)
			{
				var elevState = DaemonTasks.QueryElevatorTaskState();
				if (elevState != null)
					Console.WriteLine($"    elevator task → OK ({elevState})");
				else
					Console.Error.WriteLine("    elevator task → FAIL (not registered)");
				ok &= elevState != null;
			}

			// User-profile associations only — this branch is the user target on Windows.
			ok &= VerifyFileAssociation(".cs", seaPath);
			var seawPath = Path.Combine(_target.BinDir, "seaw.exe");
			if (File.Exists(seawPath))
				ok &= VerifyFileAssociation(".csw", seawPath);
		}

		if (!ok)
		{
			Console.Error.WriteLine();
			Console.Error.WriteLine(_target.IsSystemTarget
				? "  ERROR: Installation verification failed. Run elevated 'seashell status --system' for details."
				: "  ERROR: Installation verification failed. Run 'seashell status' for details.");
		}
		return ok;
	}

	/// <summary>
	/// Wait for the daemon of THIS version to answer. A ping where nothing listens fails at
	/// once; the budget is for a slow machine.
	/// </summary>
	public async Task<bool> DaemonLiveAsync(string label)
	{
		var budget = TimeSpan.FromSeconds(45);
		if (await PingUntilAsync(budget, _ => true) is { } ping)
		{
			Console.WriteLine($"    {label} → OK (pid {ping.Pid}, v{ping.Version})");
			return true;
		}
		Console.Error.WriteLine($"    {label} → FAIL (it did not answer within {budget.TotalSeconds:0}s)");
		return false;
	}

	/// <summary>Whether this version's daemon runs already.</summary>
	public async Task<bool> DaemonAnswersAsync() => await PingAsync() != null;

	/// <summary>
	/// Whether a daemon that does not answer is in the way of a new one. Not on Linux: a new
	/// daemon takes over the socket, and one that we can't reach may be that of a login or a
	/// cron job with another runtime directory.
	/// </summary>
	public bool DaemonBlocks() =>
		_target.IsWindows && InstalledProcesses.Find(_target.VersionDir, InstalledProcesses.Daemon).Any();

	private string DaemonAddress => TransportEndpoint.GetDaemonAddress(_target.Identity.Token, _target.Version);

	/// <summary>Whether a process of this version's daemon or elevator appears within <paramref name="budget"/>.</summary>
	public async Task<bool> ProcessStartsAsync(string name, TimeSpan budget)
	{
		var waited = Stopwatch.StartNew();
		while (!InstalledProcesses.Find(_target.VersionDir, name).Any())
		{
			if (waited.Elapsed > budget) return false;
			await Task.Delay(100);
		}
		return true;
	}

	/// <summary>Whether this version's elevator is there already.</summary>
	public async Task<bool> ElevatorConnectedAsync() => await PingAsync() is { ElevatorVersion: not null };

	/// <summary>
	/// The elevator connects to the daemon, which then reports it: this proves both and the
	/// connection between them.
	/// </summary>
	public async Task ElevatorRegisteredAsync()
	{
		var budget = TimeSpan.FromSeconds(30);
		Console.WriteLine(await PingUntilAsync(budget, p => p.ElevatorVersion != null) is { } ping
			? $"    elevator → OK (v{ping.ElevatorVersion}, registered with daemon)"
			: $"    elevator → WARNING (did not register with the daemon within {budget.TotalSeconds:0}s)");
	}

	private async Task<PingResponse?> PingUntilAsync(TimeSpan budget, Func<PingResponse, bool> accept)
	{
		var waited = Stopwatch.StartNew();
		while (true)
		{
			if (await PingAsync() is { } ping && accept(ping)) return ping;
			if (waited.Elapsed > budget) return null;
			await Task.Delay(100);
		}
	}

	// Only at the address where a sea started here looks
	private async Task<PingResponse?> PingAsync() =>
		await DaemonIpc.PingAsync(DaemonAddress, timeoutMs: 1000) is { } ping
		&& VerificationRules.DaemonReportsVersion(ping.Version, _target.Version) ? ping : null;

	/// <summary>
	/// The install ships its own <c>seashell</c> (so <c>seashell update</c>
	/// works without a global tool). On Unix it must be executable.
	/// </summary>
	private bool VerifySeashell()
	{
		var path = Path.Combine(_target.BinDir, _target.IsWindows ? "seashell.exe" : "seashell");
		if (!File.Exists(path))
		{
			Console.Error.WriteLine($"    seashell → FAIL (not found: {path})");
			return false;
		}

		if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) == 0)
		{
			Console.Error.WriteLine($"    seashell → FAIL (not executable: {path})");
			return false;
		}
		Console.WriteLine("    seashell → OK");
		return true;
	}

	/// <summary>Unix: the user-profile pass links the commands from <c>~/.local/bin</c>.</summary>
	private bool VerifyLinks()
	{
		if (_target.IsWindows || !_target.Scope.EditUserProfilePath) return true;
		var ok = true;
		foreach (var name in new[] { "sea", "seashell" })
		{
			var link = Path.Combine(PathEnvironment.LocalBinDir(), name);
			var linkTarget = new FileInfo(link).LinkTarget;
			var expected = Path.Combine(SeaShellPaths.CurrentBinDir, name);
			if (string.Equals(linkTarget, expected, StringComparison.Ordinal))
				Console.WriteLine($"    {name} → OK ({link} -> {linkTarget})");
			else
			{
				Console.Error.WriteLine($"    {name} → FAIL ({link} -> {linkTarget ?? "<missing>"}, expected {expected})");
				ok = false;
			}
		}
		return ok;
	}

	private bool VerifyMarkerPointsToExistingFile(string marker, string label)
	{
		var path = MarkerFile.Read(_target.VersionDir, marker);
		if (!string.IsNullOrEmpty(path) && File.Exists(path))
		{
			Console.WriteLine($"    {label} → OK ({Path.GetFileName(path)})");
			return true;
		}
		Console.Error.WriteLine($"    {label} → FAIL (marker: {path ?? "<missing>"})");
		return false;
	}

	private static bool VerifyFileAssociation(string extension, string expectedExe)
	{
		// HKCU shell associations are a Windows concept; the caller only reaches
		// this for a Windows target. The guard keeps the registry access honest.
		if (!OperatingSystem.IsWindows()) return false;
		var progId = $"SeaShell_{extension.TrimStart('.').Replace(".", "_")}";
		try
		{
			using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
				$@"Software\Classes\{progId}\shell\open\command", writable: false);
			var command = key?.GetValue("")?.ToString() ?? "";
			if (VerificationRules.FileAssociationPointsTo(command, expectedExe))
			{
				Console.WriteLine($"    {extension} association → OK");
				return true;
			}
			Console.Error.WriteLine($"    {extension} association → FAIL (command: {command})");
			return false;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"    {extension} association → FAIL ({ex.Message})");
			return false;
		}
	}
}