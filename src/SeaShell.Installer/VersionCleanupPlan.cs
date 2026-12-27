using System;
using System.Collections.Generic;
using System.Linq;

namespace SeaShell.Installer;

/// <summary>
/// Which installed versions an install pass may clean up.
/// </summary>
public static class VersionCleanupPlan
{
	/// <summary>
	/// Versions strictly older than the one being installed, oldest first.
	/// The current version and anything newer are never candidates; an
	/// unparseable installer version disables cleanup entirely.
	/// </summary>
	public static IReadOnlyList<(Version Version, string Directory)> SelectOldestFirst(
		IEnumerable<(Version Version, string Directory)> installed,
		Version? installerVersion)
	{
		if (installerVersion == null) return Array.Empty<(Version, string)>();

		var older = installed.Where(v => v.Version < installerVersion).ToList();
		older.Sort((a, b) => a.Version.CompareTo(b.Version));
		return older;
	}
}
