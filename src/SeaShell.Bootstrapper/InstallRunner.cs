using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SeaShell;
using SeaShell.Installer;

namespace SeaShell.Bootstrapper;

/// <summary>
/// One install pass's outcome: the exit code it contributes, how the pass
/// ended (installed, already satisfied, skipped because a newer version is
/// active, failed), and whether it registered the elevator. The caller needs
/// these when recording the scope.
/// </summary>
internal readonly record struct InstallOutcome(int ExitCode, PassResult Result, bool ElevatorRegistered = false)
{
	public static InstallOutcome Failed => new(1, PassResult.Failed);
}

/// <summary>What one pass is asked to do beyond the target's own step matrix.</summary>
/// <param name="RegisterElevator">User pass: register the elevator task (the process is elevated).</param>
/// <param name="IfNeeded">Skip the target when it already has this version and every requested part.</param>
/// <param name="KeepGlobalTool">The run that started this one executes from the global tool.</param>
internal sealed record InstallPassOptions(bool RegisterElevator, bool IfNeeded, bool KeepGlobalTool);

/// <summary>
/// The install flow for a single target. The new version is put next to the active one,
/// checked, and its daemon started and asked for an answer; only then is it activated by
/// switching <c>current</c>. Until that moment the active version is not touched, and a
/// failure removes the new one again. After it the install doesn't go back: what is left
/// (PATH, associations, removing old versions) can be repeated by running it again, which an
/// update does by itself as long as <see cref="MarkerFile.InstallPending"/> is there.
/// </summary>
internal sealed class InstallRunner
{
	private readonly InstallTarget _target;
	private readonly BootstrapperOptions _options;
	private readonly InstallPassOptions _pass;

	public InstallRunner(InstallTarget target, BootstrapperOptions options, InstallPassOptions pass)
	{
		_target = target;
		_options = options;
		_pass = pass;
	}

	public async Task<InstallOutcome> RunAsync()
	{
		if (!ElevationPolicy.IsSatisfied(_options.SystemMode, Elevation.IsElevatedOrRoot(_target.IsWindows)))
		{
			Console.Error.WriteLine($"  ERROR: {ElevationPolicy.SystemRequiresElevation}");
			return InstallOutcome.Failed;
		}

		// Lock is scoped to the TARGET identity — two elevated admins racing a
		// --system install contend on the same lock.
		using var installLock = InstallLock.TryAcquire(_target.Identity, TimeSpan.FromSeconds(30),
			() => Console.WriteLine("  Waiting for another install, uninstall or removal to finish..."));
		if (installLock == null)
		{
			Console.Error.WriteLine("seashell: another install or uninstall is in progress");
			return InstallOutcome.Failed;
		}

		Console.WriteLine($"{{~}} SeaShell Installer v{_target.Version}{(_options.SystemMode ? " (system)" : "")}");
		Console.WriteLine();

		// 1. Platform info
		Console.WriteLine($"  Platform:  {EnvironmentProbe.CurrentRid(_target.IsWindows)}");
		Console.WriteLine($"  Target:    {_target.DisplayName}");
		Console.WriteLine($"  Version:   {_target.VersionDir}");

		// A stale bootstrapper must not disturb a newer active installation. In
		// particular, stopping its daemon and re-registering this version's task
		// would leave `current` on the newer version while booting the older one.
		// This is the first thing after the target lock is acquired and before
		// anything below touches the filesystem, Task Scheduler, or a process.
		var gate = InstallGate.Evaluate(
			VersionDiscovery.GetCurrentVersion(_target.DataDir), _target.Version);
		if (gate.Outcome == InstallGateOutcome.SkipNewerVersionActive)
		{
			Console.WriteLine();
			Console.WriteLine($"  Newer version already active: v{gate.ActiveVersion}");
			Console.WriteLine($"  Skipping v{_target.Version} for {_target.DisplayName}; no binaries, tasks, or running processes were changed.");
			Console.WriteLine($"  Use a v{gate.ActiveVersion} or newer bootstrapper to update or repair this target.");
			return new InstallOutcome(0, PassResult.SkippedNewer);
		}

		// Update mode: decided here, under this target's lock, from what is on
		// the target now — another install may have finished in the meantime.
		if (_pass.IfNeeded)
		{
			var parts = _pass.RegisterElevator ? ScopeParts.Elevator : ScopeParts.None;
			var facts = ScopeProbe.ReadFacts(_target.DataDir, _target.IsWindows,
				EmbeddedArchive.Manifest(EnvironmentProbe.CurrentRid(_target.IsWindows)));
			var passScope = _target.IsSystemTarget ? InstallPassScope.System : InstallPassScope.User;
			if (UpdateDecision.Decide(passScope, parts, facts, _target.Version, _target.IsWindows) == UpdateTargetAction.Skip)
			{
				Console.WriteLine();
				Console.WriteLine($"  Already at v{_target.Version} with every requested part; nothing to do for {_target.DisplayName}.");
				return new InstallOutcome(0, PassResult.Satisfied);
			}
		}

		InstallFault.SystemPass = _target.IsSystemTarget || (!_target.IsWindows && Elevation.IsElevatedOrRoot(false));
		var seaPath = Path.Combine(_target.BinDir, _target.IsWindows ? "sea.exe" : "sea");
		var verifier = new InstallationVerifier(_target);
		var cleaner = new OldVersionCleaner(_target);
		var elevatorRegistered = false;

		// Pre-0.5.0 only: its directories can't be moved while it runs
		if (LegacyCleanup.HasOnlyFlatLayout(_target.DataDir))
		{
			await InstanceStopper.StopAsync(_target);
			LegacyCleanup.SweepFilesystem(_target.DataDir, Log);
		}

		try
		{
			// A repair replaces files that may be in use: stop this version, and only this one
			var rid = EnvironmentProbe.CurrentRid(_target.IsWindows);
			var replacing = Directory.Exists(_target.BinDir) && EmbeddedArchive.Differs(rid, _target.BinDir);
			if (replacing) await InstanceStopper.StopVersionAsync(_target.Identity, _target.VersionDir);

			if (!Stage(rid)
				|| !verifier.CheckStaged(seaPath, EmbeddedArchive.Manifest(rid))
				|| !RegisterTasks(replacing, out elevatorRegistered)
				|| !await EnsureDaemonAsync(verifier, seaPath)
				|| InstallFault.At("before-switch"))
				return await NotActivatedAsync(cleaner);

			JunctionHelper.RemoveTemporaries(_target.CurrentDir);
			JunctionHelper.CreateOrUpdate(_target.CurrentDir, _target.VersionDir);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"  ERROR: {ex}");
			return await NotActivatedAsync(cleaner);
		}
		Console.WriteLine($"  current -> v{_target.Version}");
		if (InstallFault.At("after-switch")) return InstallOutcome.Failed with { ElevatorRegistered = elevatorRegistered };

		// Associations name a version's directory: the old one stays until they are changed
		var associated = WireUp(seaPath);
		if (elevatorRegistered) await StartElevatorAsync(verifier);
		if (associated) await cleaner.CleanAsync();

		Console.WriteLine();
		var verified = await verifier.VerifyAsync(seaPath, _pass.RegisterElevator);
		if (!associated)
			Console.Error.WriteLine("  ERROR: a file association could not be written (see above); the old version is kept until an install succeeds.");
		if (!verified || !associated)
			return InstallOutcome.Failed with { ElevatorRegistered = elevatorRegistered };
		MarkerFile.Delete(_target.VersionDir, MarkerFile.InstallPending);

		Console.WriteLine();
		Console.WriteLine("  {~} Done! Run 'sea' to start.");
		return new InstallOutcome(0, PassResult.Installed, elevatorRegistered);
	}

	private static void Log(string message) => Console.WriteLine($"  {message}");

	// ── Before the switch: nothing here touches the active version ──────

	private async Task<InstallOutcome> NotActivatedAsync(OldVersionCleaner cleaner)
	{
		Console.Error.WriteLine();
		if (VerificationRules.JunctionPointsToVersion(JunctionHelper.ReadTarget(_target.CurrentDir), _target.VersionDir))
		{
			Console.Error.WriteLine($"  ERROR: v{_target.Version} is the active version and could not be repaired (see above).");
			Console.Error.WriteLine("         Run the install again when the cause is gone.");
			return InstallOutcome.Failed;
		}

		var active = VersionDiscovery.GetCurrentVersion(_target.DataDir);
		Console.Error.WriteLine($"  ERROR: v{_target.Version} was not activated (see above); removing it."
			+ (active != null ? $" v{active} stays active." : ""));
		await cleaner.RemoveThisVersionAsync();
		return InstallOutcome.Failed;
	}

	/// <summary>Put this version's files and markers in its own directory.</summary>
	private bool Stage(string rid)
	{
		Directory.CreateDirectory(_target.BinDir);
		Directory.CreateDirectory(_target.CacheDir);
		MarkerFile.Write(_target.VersionDir, MarkerFile.InstallPending, "");

		if (!EmbeddedArchive.ExtractTo(rid, _target.BinDir)) return false;

		// Zip extraction does not carry the execute bits. The root install in
		// /var/lib/seashell is root's own and is not shared with other users; group/other
		// bits only mirror the usual 0755 of an installed executable.
		if (!OperatingSystem.IsWindows())
		{
			foreach (var name in new[] { "sea", "seashell", "seashell-daemon", "seashell-elevator" })
			{
				var path = Path.Combine(_target.BinDir, name);
				if (File.Exists(path))
					File.SetUnixFileMode(path, File.GetUnixFileMode(path)
						| UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
			}
		}

		WriteBinaryMarker(MarkerFile.DaemonPath, "seashell-daemon");
		WriteBinaryMarker(MarkerFile.ElevatorPath, "seashell-elevator");
		return true;
	}

	private void WriteBinaryMarker(string marker, string name)
	{
		var binary = new[] { _target.IsWindows ? $"{name}.exe" : name, $"{name}.dll" }
			.Select(f => Path.Combine(_target.BinDir, f)).FirstOrDefault(File.Exists);
		if (binary != null) MarkerFile.Write(_target.VersionDir, marker, binary);
		Console.WriteLine($"  {marker}: {(binary != null ? "ok" : "not found")}");
	}

	/// <summary>
	/// Windows: register this version's tasks next to those of the active one (their names
	/// carry the version). A task that is there stays unless files were replaced: its
	/// process may be running.
	/// </summary>
	private bool RegisterTasks(bool replacing, out bool elevatorRegistered)
	{
		elevatorRegistered = false;
		bool Registered(string marker) => !replacing
			&& MarkerFile.Read(_target.VersionDir, marker) is { Length: > 0 } task
			&& TaskQuery.Probe(task) == PartPresence.Present;

		if (_target.Scope.RegisterSystemDaemon)
		{
			if (!Registered(MarkerFile.DaemonTask))
			{
				Console.WriteLine("  Registering daemon (SYSTEM, boot trigger)...");
				if (DaemonTasks.InstallSystemDaemon(_target.Identity, Log) != 0) return false;
			}
			RegisterEventLogSource();
			return !InstallFault.At("tasks");
		}
		if (!_target.Scope.RegisterUserTasks) return true;

		if (!Registered(MarkerFile.DaemonTask))
		{
			Console.WriteLine("  Registering daemon...");
			if (DaemonTasks.InstallDaemon(_target.Identity, Log) != 0) return false;
		}
		if (InstallFault.At("tasks")) return false;

		if (_pass.RegisterElevator)
		{
			if (!Registered(MarkerFile.ElevatorTask))
			{
				Console.WriteLine("  Registering elevator (elevated)...");
				if (DaemonTasks.InstallElevator(_target.Identity, Log) != 0) return false;
			}
			elevatorRegistered = true;
			RegisterEventLogSource();
		}
		else if (!Elevation.IsElevated(true))
		{
			Console.WriteLine("  Elevator skipped (not elevated). To register it (one UAC prompt):");
			Console.WriteLine("    seashell install --all");
		}
		else
			Console.WriteLine("  Elevator skipped (not in the requested scope).");
		return true;
	}

	/// <summary>
	/// Start this version's daemon the way the first <c>sea</c> would, and wait for its
	/// answer. It has its own pipe or socket, next to that of the active version.
	/// </summary>
	private async Task<bool> EnsureDaemonAsync(InstallationVerifier verifier, string seaPath)
	{
		if (!await verifier.DaemonAnswersAsync())
		{
			// It is there but doesn't answer: just starting, or hung, and then it blocks a new one
			if (verifier.DaemonBlocks())
			{
				await Task.Delay(1000);
				if (!await verifier.DaemonAnswersAsync())
				{
					Console.WriteLine("  The daemon of this version runs but does not answer; restarting it.");
					await InstanceStopper.StopVersionAsync(_target.Identity, _target.VersionDir);
				}
			}
		}
		if (!await verifier.DaemonAnswersAsync())
		{
			Console.WriteLine("  Starting daemon...");
			if (_target.IsSystemTarget)
			{
				if (!DaemonTasks.TryRunSystemDaemonTask())
					Console.WriteLine("  WARNING: could not start the SYSTEM daemon task");
			}
			else if (!_target.IsWindows)
				PrintIfAny(EnvironmentProbe.RunProcess(seaPath, "--daemon-start"));
			else if (!DaemonTasks.TryRunDaemonTask() || !await verifier.ProcessStartsAsync(InstalledProcesses.Daemon, TimeSpan.FromSeconds(5)))
			{
				// The task needs a desktop session of this user; over SSH there may be none
				Console.WriteLine("  The daemon task does not run here (no desktop session?); starting the daemon directly.");
				PrintIfAny(EnvironmentProbe.RunProcess(seaPath, "--daemon-start --no-task"));
			}
		}
		if (InstallFault.At("daemon")) return false;
		return await verifier.DaemonLiveAsync(_target.IsSystemTarget ? "daemon (SYSTEM)" : "daemon");
	}

	private static void PrintIfAny(string output)
	{
		if (output.Trim() is { Length: > 0 } text) Console.WriteLine($"    {text}");
	}

	// ── After the switch ───────────────────────────────────────────────

	/// <summary>
	/// PATH, links, schedules and associations of the user's profile, and what installs
	/// before 0.6.0 left. False when an association could not be written.
	/// </summary>
	private bool WireUp(string seaPath)
	{
		LegacyCleanup.SweepFilesystem(_target.DataDir, Log);
		LegacyCleanup.SweepStaleTempDir(Log);
		if (_target.Scope.SweepLegacySystemArtifacts)
		{
			// Pre-0.6.0 --system installs ran `dotnet tool install` under SYSTEM's
			// profile via a transient task; remove that footprint.
			LegacyCleanup.SweepLegacySystemArtifacts(Log);
		}
		else if (_target.Scope.StripLegacyBinFromUserPath)
			PathEnvironment.StripLegacyBinEntries(_target);
		if (_target.Scope.CleanLegacyCommonInstall)
			LegacyCommonInstallCleaner.Clean(_target.IsWindows);

		// Not for SYSTEM: that would edit the invoking admin's HKCU, not SYSTEM's, and SYSTEM
		// consumers find binaries via markers, not PATH.
		if (_target.Scope.EditUserProfilePath)
		{
			PathEnvironment.Add(_target);
			// The installed seashell supersedes an older global tool, which would
			// otherwise answer `seashell update` with its old alias.
			GlobalTool.HandleOlderThan(_target.Version, _pass.KeepGlobalTool);
		}

		// Schedules created under a prior layout keep pointing at the current install.
		// SYSTEM doesn't own user-scoped schedules.
		if (_target.Scope.RefreshScheduledTaskPaths)
		{
			if (_target.IsWindows) TaskPathRefresher.RefreshWindows(Log);
			else TaskPathRefresher.RefreshLinux(Log);
		}

		if (!_target.Scope.EditFileAssociations) return true;
		Console.WriteLine("  Registering file associations...");
		var ok = FileAssoc.Associate(".cs", seaPath, Log) == 0;
		var seawPath = Path.Combine(_target.BinDir, "seaw.exe");
		if (File.Exists(seawPath)) ok &= FileAssoc.Associate(".csw", seawPath, Log) == 0;
		return ok;
	}

	// A warning only: scripts run without it, and it retries by itself
	private static async Task StartElevatorAsync(InstallationVerifier verifier)
	{
		if (await verifier.ElevatorConnectedAsync()) return;
		Console.WriteLine("  Starting elevator...");
		if (!DaemonTasks.TryRunElevatorTask())
			Console.WriteLine("  WARNING: could not start the elevator task");
		else if (!await verifier.ProcessStartsAsync(InstalledProcesses.Elevator, TimeSpan.FromSeconds(5)))
			Console.WriteLine("  The elevator does not run here (no desktop session?); it starts at the next logon.");
		else
			await verifier.ElevatorRegisteredAsync();
	}

	/// <summary>Event Log source registration — needs elevation on Windows.</summary>
	private static void RegisterEventLogSource()
	{
		if (!OperatingSystem.IsWindows()) return;
		try
		{
			if (!EventLog.SourceExists("SeaShell"))
			{
				EventLog.CreateEventSource("SeaShell", "Application");
				Console.WriteLine("  Registered Event Log source: SeaShell");
			}
		}
		catch { }
	}
}