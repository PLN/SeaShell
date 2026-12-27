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
		foreach (var (version, dir) in older)
		{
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
			DaemonTasks.RemoveOtherVersionTasks(_target.Identity, msg => Console.WriteLine($"    {msg}"));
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
