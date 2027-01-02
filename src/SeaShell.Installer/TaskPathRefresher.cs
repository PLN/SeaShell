using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using SeaShell;

namespace SeaShell.Installer;

/// <summary>
/// Updates scheduled scripts that an older SeaShell created: the jobs in Task Scheduler
/// (Windows) get the <c>current</c> path and today's triggers, crontab entries (Linux) the
/// path. Run from <c>seashell install</c>, before old versions are removed.
/// </summary>
public static class TaskPathRefresher
{
	private const string CronTag = "# seashell:";

	// ── Pure rewrite core (unit-testable, no process spawning) ──────────

	/// <summary>
	/// Rewrite the sea binary path in a crontab line tagged with <c># seashell:...</c>.
	/// The automatic-update line (<see cref="AutoUpdatePlan.CronTag"/>) is outside
	/// that tag and never matches.
	/// Matches the token immediately following <c>&amp;&amp; </c> (produced by
	/// ScriptScheduler's BuildCronLine). Returns null if the line has no seashell tag,
	/// no matching <c>&amp;&amp; </c> prefix, or the path already equals
	/// <paramref name="newSeaPath"/>.
	/// </summary>
	public static string? RewriteCronLine(string line, string newSeaPath)
	{
		if (line.IndexOf(CronTag, StringComparison.Ordinal) < 0) return null;

		var match = Regex.Match(line, @"&& ('[^']*'|\S+)");
		if (!match.Success) return null;

		var captured = match.Groups[1].Value;
		var oldPath = captured.StartsWith('\'') && captured.EndsWith('\'')
			? captured[1..^1].Replace("'\\''", "'")
			: captured;

		if (string.Equals(oldPath, newSeaPath, StringComparison.Ordinal)) return null;

		var newQuoted = ShellQuote(newSeaPath);
		var start = match.Groups[1].Index;
		var len = match.Groups[1].Length;
		return line[..start] + newQuoted + line[(start + len)..];
	}

	private static string ShellQuote(string s) =>
		s.Contains(' ') || s.Contains('\'')
			? $"'{s.Replace("'", "'\\''")}'"
			: s;

	// ── Windows and Linux ───────────────────────────────────────────────

	/// <summary>
	/// On Windows: update the current user's scheduled scripts (see <see cref="ScriptTaskXml.Update"/>).
	/// A job that can't be changed is reported and left; the cleanup keeps the version it starts from.
	/// </summary>
	public static void RefreshWindows(Action<string>? log)
	{
		if (OperatingSystem.IsWindows()) RefreshWindows(TaskQuery.Folder, SeaShellPaths.DataDir, log);
	}

	/// <summary>Same, for the jobs of an explicit Task Scheduler folder.</summary>
	[SupportedOSPlatform("windows")]
	public static void RefreshWindows(string folder, string dataDir, Action<string>? log)
	{
		if (ScriptTasks.List(out var unreadable, folder) is not { } tasks)
		{
			log?.Invoke($"Could not read the scheduled scripts, so none were updated: {unreadable!.Message}");
			return;
		}
		foreach (var task in tasks)
		{
			if (SeaShellTaskNames.ScriptOf(task.Path, Environment.UserName) is not { } name) continue;
			try
			{
				if (ScriptTaskXml.Update(task.Xml, dataDir) is not { } update) continue;
				var error = ScriptTasks.Update(task.Path, update.Xml);
				log?.Invoke(error == null
					? $"Updated scheduled script '{name}': {update.Changes}"
					: $"Could not update scheduled script '{name}': {error.Message}"
						+ (error.AccessDenied ? " 'dnx SeaShell install' from an elevated console can do it." : ""));
			}
			catch (Exception ex)
			{
				log?.Invoke($"Could not update scheduled script '{name}': {ex.Message}");
			}
		}
	}

	/// <summary>
	/// On Linux: rewrite any <c># seashell:...</c>-tagged crontab line whose sea path
	/// differs from <c>{CurrentBinDir}/sea</c>.
	/// </summary>
	public static void RefreshLinux(Action<string>? log)
	{
		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

		var targetSea = Path.Combine(SeaShellPaths.CurrentBinDir, "sea");
		var lines = ReadCrontab();
		var changed = false;
		var refreshed = 0;

		for (var i = 0; i < lines.Count; i++)
		{
			var rewritten = RewriteCronLine(lines[i], targetSea);
			if (rewritten == null) continue;
			lines[i] = rewritten;
			changed = true;
			refreshed++;
		}

		if (!changed) return;
		if (WriteCrontab(lines))
			log?.Invoke($"Refreshed {refreshed} crontab entry(ies) to {targetSea}");
		else
			log?.Invoke("Failed to write crontab.");
	}

	// ── Helpers ─────────────────────────────────────────────────────────

	private static List<string> ReadCrontab()
	{
		try
		{
			var psi = new ProcessStartInfo("crontab", "-l")
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			using var proc = Process.Start(psi)!;
			var output = proc.StandardOutput.ReadToEnd();
			proc.WaitForExit(3_000);
			if (proc.ExitCode != 0) return new List<string>();
			return output.Split('\n').ToList();
		}
		catch { return new List<string>(); }
	}

	private static bool WriteCrontab(List<string> lines)
	{
		var tmpFile = Path.GetTempFileName();
		try
		{
			while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
				lines.RemoveAt(lines.Count - 1);
			File.WriteAllText(tmpFile, string.Join("\n", lines) + "\n");

			var psi = new ProcessStartInfo("crontab", tmpFile)
			{
				UseShellExecute = false,
				RedirectStandardError = true,
			};
			using var proc = Process.Start(psi)!;
			proc.WaitForExit(3_000);
			return proc.ExitCode == 0;
		}
		finally
		{
			try { File.Delete(tmpFile); } catch { }
		}
	}
}
