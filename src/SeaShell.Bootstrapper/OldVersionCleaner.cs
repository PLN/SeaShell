using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SeaShell;
using SeaShell.Installer;

namespace SeaShell.Bootstrapper;

/// <summary>
/// Remove the versions that this install supersedes. One that is still in use keeps running
/// and keeps its directory; it only loses its tasks and markers, so nothing new starts from
/// it. The new daemon's hourly sweep or a later install stops it and removes it once it is idle.
/// One that a scheduled script still starts from stays installed.
/// </summary>
internal sealed class OldVersionCleaner
{
	private readonly InstallTarget _target;

	public OldVersionCleaner(InstallTarget target) => _target = target;

	public async Task CleanAsync()
	{
		RetryLeftovers();
		var mine = System.Version.TryParse(_target.Version, out var mv) ? mv : null;
		var older = VersionCleanupPlan.SelectOldestFirst(VersionDiscovery.EnumerateVersions(_target.DataDir), mine);
		if (older.Count > 0)
		{
			Console.WriteLine();
			Console.WriteLine("  Cleaning up old versions:");
		}
		var jobs = ScriptJobs();
		var kept = new List<Version>();
		foreach (var (version, dir) in older)
		{
			// A job the install could not change: without this version it would fail from now on
			var inside = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
			var startsHere = jobs.Where(j => j.Programs.Any(p => p.StartsWith(inside, StringComparison.OrdinalIgnoreCase)))
				.Select(j => $"'{j.Name}'").ToList();
			if (startsHere.Count > 0)
			{
				Console.WriteLine($"    v{version}: kept, scheduled script {string.Join(", ", startsHere)} still starts from it");
				KeepInstalled(dir);
				kept.Add(version);
				continue;
			}

			// With the markers gone BinaryDiscovery no longer returns this version
			MarkerFile.Delete(dir, MarkerFile.DaemonPath);
			MarkerFile.Delete(dir, MarkerFile.ElevatorPath);

			var inUse = await VersionInUse.FindAsync(_target.Identity, version, dir);
			if (inUse == null) await InstanceStopper.StopVersionAsync(_target.Identity, dir);
			Console.WriteLine($"    v{version}: " + (inUse == null
				? Remove(dir)
				: $"in use ({inUse}): left running, removed later"));
			InstallFault.At("retire");
		}
		if (_target.IsWindows)
			DaemonTasks.RemoveOtherVersionTasks(_target.Identity, kept, msg => Console.WriteLine($"    {msg}"));
	}

	// An earlier install may have retired it while it was in use. Without its markers the
	// daemon's sweep would remove it as soon as nothing runs from it.
	private static void KeepInstalled(string dir)
	{
		try
		{
			MarkerFile.WriteBinary(dir, MarkerFile.DaemonPath, "seashell-daemon");
			MarkerFile.WriteBinary(dir, MarkerFile.ElevatorPath, "seashell-elevator");
		}
		catch (Exception ex)
		{
			Console.WriteLine($"    WARNING: it may still be removed when nothing runs from it: {ex.Message}");
		}
	}

	// The scheduled scripts and what they start. None when they can't be read, which the update
	// of the jobs just reported, and none for SYSTEM, whose jobs an install doesn't update.
	private List<(string Name, IReadOnlyList<string> Programs)> ScriptJobs()
	{
		if (!OperatingSystem.IsWindows() || !_target.Scope.RefreshScheduledTaskPaths) return [];
		return (ScriptTasks.List(out _) ?? [])
			.Select(t => (SeaShellTaskNames.NameOf(t.Path), ScriptTaskXml.Programs(t.Xml))).ToList();
	}

	/// <summary>Undo an install of this version that was not activated.</summary>
	public async Task RemoveThisVersionAsync()
	{
		MarkerFile.Delete(_target.VersionDir, MarkerFile.DaemonPath);
		MarkerFile.Delete(_target.VersionDir, MarkerFile.ElevatorPath);
		await InstanceStopper.StopVersionAsync(_target.Identity, _target.VersionDir);
		if (_target.IsWindows)
			DaemonTasks.RemoveThisVersionTasks(_target.Identity, msg => Console.WriteLine($"    {msg}"));
		if (Directory.Exists(_target.VersionDir))
			Console.WriteLine($"    v{_target.Version}: {Remove(_target.VersionDir)}");
	}

	// The directory goes as a whole or not at all: a running script or seaw window that still
	// executes from it keeps every file it may still load.
	private static string Remove(string dir)
	{
		var (result, detail) = VersionDirRemoval.Remove(dir);
		return result switch
		{
			VersionDirRemovalResult.Removed => "removed",
			VersionDirRemovalResult.PartlyRemoved => $"partly removed ({detail})",
			_ => $"{detail}; kept for now (removed by a later install or the daemon's sweep)",
		};
	}

	// `.removing-` directories an earlier cleanup moved aside but could not
	// delete: probed again, removed only once nothing uses them.
	private void RetryLeftovers()
	{
		string[] leftovers;
		try { leftovers = Directory.GetDirectories(_target.DataDir, "*" + VersionDirRemoval.RemovingMarker + "*"); }
		catch { return; }
		foreach (var dir in leftovers)
		{
			var (result, detail) = VersionDirRemoval.RemoveLeftover(dir);
			Console.WriteLine(result == VersionDirRemovalResult.Removed
				? $"  Removed {Path.GetFileName(dir)} (left by an earlier cleanup)"
				: $"  {Path.GetFileName(dir)} (left by an earlier cleanup): {detail}; kept for now");
		}
	}
}
