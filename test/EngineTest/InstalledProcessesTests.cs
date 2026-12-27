using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SeaShell.Engine;
using SeaShell.Installer;
using Xunit;

namespace SeaShell.Engine.Tests;

/// <summary>
/// The installer's last-resort kill. It went by process name, so installing for one
/// account ended the daemons of every account the installer could reach.
/// </summary>
public sealed class InstalledProcessesTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), $"seashell-kill-test-{Guid.NewGuid():N}");

	public void Dispose()
	{
		try { Directory.Delete(_root, recursive: true); } catch { }
	}

	// A stand-in daemon: a process with the daemon's name that runs from this install
	private Process StartDaemon(string install, bool viaDotnet = false)
	{
		var script = Path.Combine(_root, "seashell-daemon.cs");
		Directory.CreateDirectory(_root);
		File.WriteAllText(script, "Console.WriteLine(1); Thread.Sleep(60_000);");
		var compiled = new ScriptCompiler(Path.Combine(_root, install)).Compile(script, Array.Empty<string>());
		Assert.True(compiled.Success, compiled.Error);

		var dll = Path.Combine(Path.GetDirectoryName(compiled.ManifestPath)!, "seashell-daemon.dll");
		var psi = viaDotnet || !compiled.DirectExe
			? new ProcessStartInfo("dotnet", new[] { "exec", dll })
			: new ProcessStartInfo(compiled.AssemblyPath!);
		psi.RedirectStandardOutput = true;
		var process = Process.Start(psi)!;
		process.StandardOutput.ReadLine(); // it runs
		return process;
	}

	[Fact]
	public void Kill_EndsOnlyTheProcessesOfThatInstall()
	{
		using var mine = StartDaemon("mine");
		using var other = StartDaemon("mine-too"); // shares the name prefix, not the directory
		using var script = StartDaemon(Path.Combine("mine", "v1", "cache")); // a user's script of that name
		try
		{
			InstalledProcesses.Kill(Path.Combine(_root, "mine"), InstalledProcesses.Daemon, InstalledProcesses.Elevator);

			Assert.True(mine.WaitForExit(10_000));
			Assert.False(other.HasExited);
			Assert.False(script.HasExited);
		}
		finally
		{
			foreach (var p in new[] { mine, other, script })
				if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); }
		}
	}

	[Fact]
	public void Find_DaemonHostedByDotnet_IsRecognizedOnLinux()
	{
		if (!OperatingSystem.IsLinux()) return;

		using var daemon = StartDaemon("mine", viaDotnet: true);
		try
		{
			Assert.Equal(daemon.Id, Assert.Single(InstalledProcesses.Find(Path.Combine(_root, "mine"), InstalledProcesses.Daemon)).Pid);
			Assert.Empty(InstalledProcesses.Find(Path.Combine(_root, "other"), InstalledProcesses.Daemon));
		}
		finally { daemon.Kill(); daemon.WaitForExit(5000); }
	}
}
