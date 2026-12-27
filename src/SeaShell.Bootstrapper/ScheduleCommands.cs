using System;
using System.Collections.Generic;
using System.Diagnostics;
using SeaShell.Installer;

namespace SeaShell.Bootstrapper;

/// <summary>
/// Script scheduling, delegated to the installed sea binary (which owns the
/// Task Scheduler / crontab entries themselves).
/// </summary>
internal sealed class ScheduleCommands
{
	private readonly InstallTarget _target;

	public ScheduleCommands(InstallTarget target) => _target = target;

	public int Schedule(string[] scheduleArgs)
	{
		var seaPath = EnvironmentProbe.FindSea(_target.BinDir, _target.IsWindows);
		if (seaPath == null)
		{
			Console.Error.WriteLine("  Not installed. Run 'seashell install' first.");
			return 1;
		}

		return scheduleArgs.Length == 0
			? RunSea(seaPath, ["--schedule-list"])
			: RunSea(seaPath, ["--schedule", .. scheduleArgs]);
	}

	public int Unschedule(string[] unschedArgs)
	{
		var seaPath = EnvironmentProbe.FindSea(_target.BinDir, _target.IsWindows);
		if (seaPath == null)
		{
			Console.Error.WriteLine("  Not installed.");
			return 1;
		}

		if (unschedArgs.Length == 0)
		{
			Console.Error.WriteLine("Usage: seashell unschedule <script.cs>");
			return 1;
		}

		return RunSea(seaPath, ["--unschedule", unschedArgs[0]]);
	}

	/// <summary>Run <c>sea</c> on this console and return its exit code.</summary>
	internal static int RunSea(string seaPath, IReadOnlyList<string> args)
	{
		try
		{
			using var proc = Process.Start(new ProcessStartInfo(seaPath, args) { UseShellExecute = false })!;
			proc.WaitForExit();
			return proc.ExitCode;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"  Could not run {seaPath}: {ex.Message}");
			return 1;
		}
	}
}
