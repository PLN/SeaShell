using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace SeaShell.Installer;

/// <summary>
/// The daemons and elevators that run from one install, for the installer's last
/// resort of killing those that ignore a stop request. An install is recognized by
/// where the executable lies, never by process name or a stored pid alone: other
/// accounts have daemons of the same name, and a pid may belong to anything by now.
/// A process whose executable cannot be read is left alone.
/// </summary>
public static class InstalledProcesses
{
	public const string Daemon = "seashell-daemon";
	public const string Elevator = "seashell-elevator";

	/// <summary>The launchers: a script, watch session or REPL that is still going on.</summary>
	public static readonly string[] Launchers = { "sea", "seaw" };

	/// <summary>
	/// Kill every process of the given names that runs from under <paramref name="directory"/>
	/// and wait briefly for it to go. Returns what was killed, for the log.
	/// </summary>
	public static IReadOnlyList<string> Kill(string directory, params string[] names)
	{
		var killed = new List<string>();
		// Find is lazy: each path is read right before its process is killed
		foreach (var (pid, path) in Find(directory, names))
		{
			try
			{
				using var process = Process.GetProcessById(pid);
				process.Kill();
				process.WaitForExit(2000);
				killed.Add($"{Path.GetFileName(path)} (pid {pid})");
			}
			catch { } // already gone, or not ours to end
		}
		return killed;
	}

	/// <summary>The processes <see cref="Kill"/> would end: pid and the file it runs from.</summary>
	public static IEnumerable<(int Pid, string Path)> Find(string directory, params string[] names)
	{
		var roots = new[] { Path.GetFullPath(directory), RealPath(directory) }
			.Where(p => p != null)
			.Select(p => Path.TrimEndingDirectorySeparator(p!) + Path.DirectorySeparatorChar)
			.Distinct()
			.ToArray();
		var candidates = OperatingSystem.IsWindows() ? WindowsProcesses(names) : LinuxProcesses();
		return candidates.Where(c => c.Pid != Environment.ProcessId && IsServiceUnder(c.Path, roots, names));
	}

	private static bool IsServiceUnder(string path, string[] roots, string[] names)
	{
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var name = Path.GetFileName(path);
		foreach (var extension in new[] { ".exe", ".dll" })
			if (name.EndsWith(extension, comparison)) name = name[..^extension.Length];
		return names.Any(n => name.Equals(n, comparison))
			&& roots.Any(r => path.StartsWith(r, comparison)
				// a script of the same name runs from the compilation cache
				&& !path[r.Length..].Split(Path.DirectorySeparatorChar).Contains("cache"));
	}

	// ── Windows ────────────────────────────────────────────────────────

	private static IEnumerable<(int Pid, string Path)> WindowsProcesses(string[] names)
	{
		foreach (var name in names)
		{
			foreach (var process in Process.GetProcessesByName(name))
			{
				using (process)
				{
					if (ImagePath(process.Id) is { } path) yield return (process.Id, path);
				}
			}
		}
	}

	// Not Process.MainModule: that needs read access to the process memory, which an
	// unelevated caller does not have for an elevated process.
	private static string? ImagePath(int pid)
	{
		var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
		if (handle == IntPtr.Zero) return null;
		try
		{
			var buffer = new StringBuilder(32768);
			var size = buffer.Capacity;
			return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
		}
		finally { CloseHandle(handle); }
	}

	// ── Linux ──────────────────────────────────────────────────────────

	private static IEnumerable<(int Pid, string Path)> LinuxProcesses()
	{
		const string deleted = " (deleted)";
		foreach (var dir in Directory.EnumerateDirectories("/proc"))
		{
			if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;

			string? executable = null;
			var arguments = Array.Empty<string>();
			try
			{
				executable = new FileInfo(Path.Combine(dir, "exe")).LinkTarget;
				// The kernel marks an executable that was removed or replaced since
				if (executable != null && executable.EndsWith(deleted, StringComparison.Ordinal))
					executable = executable[..^deleted.Length];
				if (Path.GetFileName(executable) == "dotnet")
					arguments = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0');
			}
			catch { } // exited meanwhile, or another user's process
			if (executable == null) continue;

			yield return (pid, executable);

			// `dotnet exec [host options] <dll> [args]`: the dll is what runs
			if (arguments.FirstOrDefault(a => a.EndsWith(".dll", StringComparison.Ordinal)) is { } dll)
				yield return (pid, dll);
		}
	}

	// ── Paths ──────────────────────────────────────────────────────────

	// Processes report the path without junctions and symlinks; the directory as
	// configured may contain them (a profile moved to another drive).
	private static string? RealPath(string directory)
	{
		if (!OperatingSystem.IsWindows()) return CacheDirsInUse.RealPath(directory);

		using var handle = CreateFile(directory, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
			FileMode.Open, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
		if (handle.IsInvalid) return null;
		var buffer = new StringBuilder(32768);
		var length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
		if (length <= 0 || length >= buffer.Capacity) return null;
		var path = buffer.ToString();
		if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
		return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
	}

	private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
	private const int FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(IntPtr handle);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
	private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
	private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, int access, FileShare share,
		IntPtr security, FileMode mode, int flags, IntPtr template);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
	private static extern int GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, StringBuilder path, int size, int flags);
}
