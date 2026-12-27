using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SeaShell;

/// <summary>
/// Cross-platform directory junction/symlink management.
/// Windows: NTFS junctions (no privilege required for directories).
/// Linux: symbolic links.
/// </summary>
public static class JunctionHelper
{
	/// <summary>
	/// Create a junction/symlink at <paramref name="junctionPath"/> pointing to
	/// <paramref name="targetPath"/>, or point an existing one there. An existing one is
	/// switched in one step: it resolves to the old or the new target at every moment.
	/// </summary>
	public static void CreateOrUpdate(string junctionPath, string targetPath)
	{
		// Refuse to replace a real file or directory. The caller should handle this case.
		if (Path.Exists(junctionPath) && !IsJunction(junctionPath))
			throw new IOException(
				$"Cannot create junction: '{junctionPath}' is a real file or directory, not a junction.");

		if (OperatingSystem.IsWindows())
			SetWindowsJunction(junctionPath, targetPath);
		else
			ReplaceSymlink(junctionPath, targetPath, directory: true);
	}

	// Not a name that could be someone else's: these sit next to the user's own files
	private static string TemporaryName(string linkPath) => $"{linkPath}{TemporaryMarker}{Guid.NewGuid():N}";

	private const string TemporaryMarker = ".seashell-";

	/// <summary>Remove what a crash during <see cref="CreateOrUpdate"/> left next to the link.</summary>
	public static void RemoveTemporaries(string linkPath)
	{
		try
		{
			foreach (var path in Directory.GetFileSystemEntries(Path.GetDirectoryName(linkPath)!, Path.GetFileName(linkPath) + TemporaryMarker + "*"))
			{
				// A link, or the empty directory that was to become one
				try { if (OperatingSystem.IsWindows()) Directory.Delete(path, false); else if (IsJunction(path)) File.Delete(path); }
				catch { }
			}
		}
		catch { }
	}

	/// <summary>
	/// Read the target of a junction/symlink. Returns null if the path is not a junction,
	/// does not exist, or points at a target that no longer exists — an orphaned link
	/// reads as "no current version" so discovery falls back instead of trusting it.
	/// </summary>
	public static string? ReadTarget(string path)
	{
		try
		{
			var target = new DirectoryInfo(path).LinkTarget;
			if (target == null) return null;
			// LinkTarget may be relative to the link's directory.
			var resolved = Path.GetFullPath(target, Path.GetDirectoryName(Path.GetFullPath(path)) ?? target);
			return Directory.Exists(resolved) ? resolved : null;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Check whether the path is a junction (Windows) or symlink (Linux).
	/// Returns false if the path does not exist. True even when the link's
	/// target is gone — the entry itself is what's being asked about.
	/// </summary>
	public static bool IsJunction(string path)
	{
		try
		{
			return new DirectoryInfo(path).LinkTarget != null;
		}
		catch
		{
			return false;
		}
	}

	// ── Linux: rename a new link over the old one ───────────────────────

	/// <summary>
	/// Create the link under a temporary name next to <paramref name="linkPath"/> and rename
	/// it over the old one. .NET's own Move methods can't replace a link to a directory.
	/// </summary>
	public static void ReplaceSymlink(string linkPath, string targetPath, bool directory)
	{
		var temp = TemporaryName(linkPath);
		if (directory) Directory.CreateSymbolicLink(temp, targetPath);
		else File.CreateSymbolicLink(temp, targetPath);

		if (rename(temp, linkPath) != 0)
		{
			var error = Marshal.GetLastPInvokeErrorMessage();
			try { File.Delete(temp); } catch { }
			throw new IOException($"Could not replace the link '{linkPath}': {error}");
		}
	}

	[DllImport("libc", SetLastError = true)]
	private static extern int rename(
		[MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

	// ── Windows: rewrite the junction in place ──────────────────────────

	[SupportedOSPlatform("windows")]
	private static void SetWindowsJunction(string junctionPath, string targetPath)
	{
		if (IsJunction(junctionPath))
		{
			WriteMountPoint(junctionPath, targetPath);
			return;
		}

		// The first one is prepared under another name: a crash in between would leave a
		// real directory, which is refused from then on.
		var temp = TemporaryName(junctionPath);
		Directory.CreateDirectory(temp);
		try
		{
			WriteMountPoint(temp, targetPath);
			Directory.Move(temp, junctionPath);
		}
		catch
		{
			try { Directory.Delete(temp, false); } catch { }
			throw;
		}
	}

	/// <summary>
	/// Make the empty directory or junction at <paramref name="junctionPath"/> a junction to
	/// <paramref name="targetPath"/>. NTFS replaces the data of an existing one as a whole.
	/// No privilege required.
	/// </summary>
	[SupportedOSPlatform("windows")]
	private static void WriteMountPoint(string junctionPath, string targetPath)
	{
		targetPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
		var substitute = Encoding.Unicode.GetBytes(@"\??\" + targetPath);
		var print = Encoding.Unicode.GetBytes(targetPath);

		// REPARSE_DATA_BUFFER: tag, data length, reserved; offset and length of the two
		// names; then the names, each with a terminator
		var data = new MemoryStream();
		using (var w = new BinaryWriter(data))
		{
			w.Write(IO_REPARSE_TAG_MOUNT_POINT);
			w.Write((ushort)(8 + substitute.Length + 2 + print.Length + 2));
			w.Write((ushort)0);
			w.Write((ushort)0);
			w.Write((ushort)substitute.Length);
			w.Write((ushort)(substitute.Length + 2));
			w.Write((ushort)print.Length);
			w.Write(substitute);
			w.Write((ushort)0);
			w.Write(print);
			w.Write((ushort)0);
		}
		var buffer = data.ToArray();

		using var handle = CreateFileW(junctionPath, GENERIC_WRITE, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
			FileMode.Open, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
		if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
		if (!DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
			throw new Win32Exception(Marshal.GetLastPInvokeError());
	}

	private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
	private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
	private const uint GENERIC_WRITE = 0x40000000;
	private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
	private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare share,
		IntPtr securityAttributes, FileMode disposition, uint flags, IntPtr template);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
		IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
