using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

using SeaShell.Ipc;

namespace SeaShell.Protocol;

// ── Abstract transport ──────────────────────────────────────────────────

/// <summary>
/// A connected bidirectional stream between CLI and daemon.
/// Wraps either a NamedPipeStream (Windows) or a UnixDomainSocket (Linux).
/// Exposes a <see cref="MessageChannel"/> for binary message framing.
/// </summary>
public sealed class TransportStream : IAsyncDisposable
{
	private readonly IDisposable? _owner; // socket or pipe that owns the stream

	/// <summary>Binary message channel over this transport.</summary>
	public MessageChannel Channel { get; }

	internal TransportStream(Stream stream, IDisposable? owner = null)
	{
		_owner = owner;
		Channel = new MessageChannel(stream, leaveOpen: false);
	}

	public async ValueTask DisposeAsync()
	{
		await Channel.DisposeAsync();
		_owner?.Dispose();
	}

	/// <summary>
	/// Send one request and wait at most <paramref name="replyTimeout"/> for the reply.
	/// Connect timeouts only cover establishing the connection; without this a peer
	/// that accepts but never answers blocks the caller forever. Throws
	/// <see cref="OperationCanceledException"/> on timeout; null means disconnect.
	/// </summary>
	public async Task<(MessageType Type, object Message)?> RequestAsync<T>(
		T request, TimeSpan replyTimeout, CancellationToken ct = default) where T : notnull
	{
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		cts.CancelAfter(replyTimeout);
		await Channel.SendAsync(request, cts.Token);
		return await Channel.ReceiveAsync(cts.Token);
	}
}

// ── Platform endpoint ───────────────────────────────────────────────────

/// <summary>
/// Resolves the platform-appropriate IPC endpoint for a given identity.
/// Windows: named pipe.  Linux: Unix domain socket.
/// </summary>
public static class TransportEndpoint
{
	/// <summary>
	/// Pipe name (Windows) or socket file path (Linux) for the daemon.
	/// Version in the address enables side-by-side: each version gets its own daemon.
	/// </summary>
	public static string GetDaemonAddress(string identity, string version) =>
		GetAddress($"seashell-{version}-{identity}");

	/// <summary>
	/// Pipe name (Windows) or socket file path (Linux) for the elevator.
	/// </summary>
	public static string GetElevatorAddress(string identity, string version) =>
		GetAddress($"seashell-elevated-{version}-{identity}");

	private static string GetAddress(string name)
	{
		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
			return name;

		// Linux/macOS: prefer XDG_RUNTIME_DIR (per-user, tmpfs, correct permissions)
		// Fallback to /tmp/ if unavailable.
		var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
		if (string.IsNullOrEmpty(runtimeDir) || !Directory.Exists(runtimeDir))
			runtimeDir = Path.GetTempPath();

		return Path.Combine(runtimeDir, $"{name}.sock");
	}

	/// <summary>
	/// The identity token for the current user: lowercase SID on Windows, uid on
	/// Unix (see <see cref="SeaShellIdentity"/>). Canonical and locale-independent —
	/// in particular, stable under LocalSystem where <see cref="Environment.UserName"/>
	/// returns <c>{MachineName}$</c> on .NET 10.
	/// </summary>
	public static string CurrentUserIdentity =>
		SeaShellIdentity.Current.Token;

	/// <summary>4-part version of the Protocol assembly, used as the side-by-side key.
	/// Includes the build number so each pipeline build gets its own daemon instance —
	/// prevents silent version mismatches between CLI and daemon.</summary>
	public static string CurrentVersion =>
		typeof(TransportEndpoint).Assembly.GetName().Version?.ToString(4) ?? "0.0.0";

	/// <summary>
	/// Enumerate all SeaShell daemon endpoints currently present on the host that
	/// match the given identity, sorted newest version first. On Windows this lists
	/// named pipes under <c>\\.\pipe\</c>; on Linux it lists socket files in
	/// <c>$XDG_RUNTIME_DIR</c> (or <see cref="Path.GetTempPath()"/> fallback).
	/// <para>
	/// This is a point-in-time snapshot. Callers must still probe each returned
	/// address to confirm the daemon is actually reachable — a zombie Linux socket
	/// file left behind by a crashed daemon, or a Windows pipe that closes between
	/// enumeration and probe, will still appear here. Pair this with
	/// <see cref="TransportClient.ProbeAsync"/> in the caller.
	/// </para>
	/// <para>
	/// Elevator endpoints (<c>seashell-elevated-*</c>) are deliberately excluded.
	/// If a consumer ever needs to enumerate those, add a sibling
	/// <c>EnumerateElevatorEndpoints</c> method.
	/// </para>
	/// </summary>
	/// <param name="identity">
	/// The identity string to filter by (typically <see cref="CurrentUserIdentity"/>).
	/// Only endpoints whose name ends with <c>-{identity}</c> are returned.
	/// </param>
	public static IReadOnlyList<(string Version, string Address)> EnumerateDaemonEndpoints(string identity)
	{
		var matches = new List<(string Version, string Address)>();
		foreach (var ep in EnumerateAll())
		{
			if (ep.IsElevator) continue;
			if (!string.Equals(ep.Identity, identity, StringComparison.Ordinal)) continue;
			matches.Add((ep.Version, ep.Address));
		}
		matches.Sort((a, b) =>
		{
			var av = System.Version.TryParse(a.Version, out var pa) ? pa : new System.Version(0, 0);
			var bv = System.Version.TryParse(b.Version, out var pb) ? pb : new System.Version(0, 0);
			return bv.CompareTo(av);
		});
		return matches;
	}

	/// <summary>
	/// Enumerate every SeaShell endpoint (daemon and elevator, every identity, every version)
	/// currently present on the host. Unlike <see cref="EnumerateDaemonEndpoints(string)"/>,
	/// this does not filter by identity and includes elevator pipes, distinguished by
	/// <c>IsElevator</c>. Used by <c>seashell status --system</c>.
	/// Same snapshot caveat: probe each entry before assuming it's reachable.
	/// </summary>
	public static IReadOnlyList<(string Version, string Identity, string Address, bool IsElevator)> EnumerateAllSeashellEndpoints() =>
		EnumerateAll();

	private static List<(string Version, string Identity, string Address, bool IsElevator)> EnumerateAll()
	{
		string[] entries;
		try
		{
			if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
			{
				entries = Directory.GetFiles(@"\\.\pipe\", "seashell-*");
			}
			else
			{
				var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
				if (string.IsNullOrEmpty(runtimeDir) || !Directory.Exists(runtimeDir))
					runtimeDir = Path.GetTempPath();
				entries = Directory.GetFiles(runtimeDir, "seashell-*.sock");
			}
		}
		catch
		{
			return new List<(string, string, string, bool)>();
		}

		var result = new List<(string Version, string Identity, string Address, bool IsElevator)>();
		foreach (var entry in entries)
		{
			if (TryParseAnyEntry(entry) is not { } parsed) continue;
			result.Add(parsed);
		}
		return result;
	}

	/// <summary>
	/// Parse an enumerated entry (a pipe path on Windows, a socket file path on
	/// Linux) into (version, identity, address). Returns null for entries that
	/// don't match the <c>seashell-{version}-{identity}</c> shape — script pipes
	/// with GUID-shaped names, attach pipes, etc.
	/// <para>
	/// The version is everything up to the FIRST hyphen (versions are dotted and
	/// never contain hyphens, and must parse as <see cref="System.Version"/>);
	/// the identity token is the remainder. This handles identity tokens that
	/// themselves contain hyphens — SID strings like <c>s-1-5-18</c> — and parses
	/// pre-0.6.0 username-based names identically, since those contain no hyphen
	/// after the version either.
	/// </para>
	/// </summary>
	private static (string Version, string Identity, string Address, bool IsElevator)? TryParseAnyEntry(string rawEntry)
	{
		string name;     // parseable basename: "seashell-{version}-{identity}" or "seashell-elevated-{version}-{identity}"
		string address;  // value to hand to TransportClient.ConnectAsync

		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			const string prefix = @"\\.\pipe\";
			if (!rawEntry.StartsWith(prefix, StringComparison.Ordinal)) return null;
			name = rawEntry[prefix.Length..];
			address = name;
		}
		else
		{
			var fileName = Path.GetFileName(rawEntry);
			if (!fileName.EndsWith(".sock", StringComparison.Ordinal)) return null;
			name = fileName[..^".sock".Length];
			address = rawEntry;
		}

		bool isElevator;
		string rest;
		if (name.StartsWith("seashell-elevated-", StringComparison.Ordinal))
		{
			isElevator = true;
			rest = name["seashell-elevated-".Length..];
		}
		else if (name.StartsWith("seashell-", StringComparison.Ordinal))
		{
			isElevator = false;
			rest = name["seashell-".Length..];
		}
		else
		{
			return null;
		}

		var firstDash = rest.IndexOf('-');
		if (firstDash <= 0 || firstDash >= rest.Length - 1) return null;

		var version = rest[..firstDash];
		var ident = rest[(firstDash + 1)..];

		// A real daemon/elevator entry always carries a dotted version. This
		// filters GUID-named script pipes ("seashell-{guid}") and attach pipes
		// ("seashell-attach-{hash}") that share the prefix.
		if (!System.Version.TryParse(version, out _)) return null;

		return (version, ident, address, isElevator);
	}
}

// ── Server (daemon side) ────────────────────────────────────────────────

/// <summary>
/// Listens for incoming connections. Uses NamedPipeServerStream on Windows,
/// Unix domain socket on Linux.
///
/// <para>
/// Maintains a pool of pre-created, concurrently-pending accept tasks so that
/// at least one listener is always active. On Windows this eliminates the
/// zero-listener gap between accept-loop iterations that otherwise surfaces
/// as <c>ERROR_FILE_NOT_FOUND</c> (which the OS may present to unprivileged
/// callers as Access Denied) for clients probing during daemon startup bursts.
/// On Linux the persistent Unix domain socket + kernel backlog makes the pool
/// unnecessary, so it degenerates to size 1.
/// </para>
///
/// <para>
/// Not thread-safe: call <see cref="AcceptAsync"/> from a single accept loop.
/// Pool tasks outlive individual <c>AcceptAsync</c> calls — only
/// <see cref="DisposeAsync"/> tears them down.
/// </para>
/// </summary>
public sealed class TransportServer : IAsyncDisposable
{
	// On Windows, 4 concurrent listening pipe instances is enough to cover any
	// realistic probe-shaped traffic — refill happens synchronously the moment
	// one transitions from listening to connected, so the pool invariant is
	// "N-1 listeners always live while a handler runs". On Linux, a single
	// accept task suffices since the kernel backlog already absorbs bursts.
	//
	// Note: this is unrelated to NamedPipeServerStream.MaxAllowedServerInstances,
	// which is the *kernel* cap on instances of a named pipe (255). Our pool
	// size is an application-level concurrency choice.
	private static readonly int s_concurrency =
		RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? 4 : 1;

	private readonly string _address;
	private readonly PipeSecurity? _pipeSecurity; // Windows only — built once, reused for every Create
	private readonly List<Task<TransportStream>> _pool = new();
	private readonly CancellationTokenSource _shutdownCts = new();
	private Socket? _unixListener;
	private bool _started;

	public TransportServer(string address)
	{
		_address = address;
		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			// Build the pipe ACL once in the constructor. Every pool instance
			// of the same pipe name must share the same security descriptor
			// and buffer/option settings — inconsistent security across instances
			// throws UnauthorizedAccessException / IOException from Create.
			_pipeSecurity = BuildPipeSecurity();
		}
	}

	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static PipeSecurity BuildPipeSecurity()
	{
		// Explicit ACL: allow the current user full access regardless of integrity level.
		// Without this, an elevated server (Elevator) blocks non-elevated clients (CLI).
		var security = new PipeSecurity();
		security.AddAccessRule(new PipeAccessRule(
			WindowsIdentity.GetCurrent().User!,
			PipeAccessRights.FullControl,
			AccessControlType.Allow));
		// Administrators get ReadWrite so an elevated installer can ping/stop
		// daemons of other identities gracefully — most importantly SYSTEM's
		// daemon during `seashell install --system`. Non-elevated members of
		// the Administrators group carry a deny-only group SID, so this grants
		// nothing without elevation.
		security.AddAccessRule(new PipeAccessRule(
			new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
			PipeAccessRights.ReadWrite,
			AccessControlType.Allow));
		return security;
	}

	/// <summary>
	/// Start listening. On Linux, binds the socket file. On both platforms,
	/// fills the listener pool so clients can connect as soon as this returns.
	/// </summary>
	public void Start()
	{
		if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			// Clean up stale socket file
			if (File.Exists(_address))
				File.Delete(_address);

			// Set restrictive umask BEFORE bind to close the TOCTOU gap —
			// the socket is created with owner-only permissions from the start.
			using (PosixUmask.RestrictiveUmask())
			{
				_unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
				_unixListener.Bind(new UnixDomainSocketEndPoint(_address));
			}
			_unixListener.Listen(8);

			// Defense-in-depth: explicitly set permissions in case umask was bypassed
			File.SetUnixFileMode(_address,
				UnixFileMode.UserRead | UnixFileMode.UserWrite);
		}

		_started = true;
		FillPool();
	}

	/// <summary>
	/// Top up the pool to <see cref="s_concurrency"/> pending accept tasks.
	/// On Windows, <c>NamedPipeServerStreamAcl.Create</c> runs synchronously
	/// and will throw from this method on ACL failure or resource exhaustion —
	/// callers should catch and retry (the pool degrades gracefully and the
	/// next successful <see cref="FillPool"/> restores it).
	/// </summary>
	private void FillPool()
	{
		while (_pool.Count < s_concurrency)
			_pool.Add(AcceptOneAsync(_shutdownCts.Token));
	}

	private Task<TransportStream> AcceptOneAsync(CancellationToken ct)
	{
		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
			return AcceptOneWindowsAsync(ct);
		return AcceptOneUnixAsync(ct);
	}

	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private Task<TransportStream> AcceptOneWindowsAsync(CancellationToken ct)
	{
		// Synchronous Create happens outside the async state machine so its
		// failures propagate directly out of FillPool instead of being buried
		// inside a faulted pool task.
		var pipe = NamedPipeServerStreamAcl.Create(
			_address,
			PipeDirection.InOut,
			NamedPipeServerStream.MaxAllowedServerInstances,
			PipeTransmissionMode.Byte,
			PipeOptions.Asynchronous,
			inBufferSize: 0,
			outBufferSize: 0,
			_pipeSecurity!);

		return WaitForConnectionAsync(pipe, ct);

		static async Task<TransportStream> WaitForConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
		{
			try
			{
				await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
				return new TransportStream(pipe, pipe);
			}
			catch
			{
				await pipe.DisposeAsync().ConfigureAwait(false);
				throw;
			}
		}
	}

	private async Task<TransportStream> AcceptOneUnixAsync(CancellationToken ct)
	{
		var socket = await _unixListener!.AcceptAsync(ct).ConfigureAwait(false);
		var stream = new NetworkStream(socket, ownsSocket: true);
		return new TransportStream(stream, socket);
	}

	/// <summary>
	/// Accept the next client connection. Never cancels pool tasks — only
	/// the current wait. Use <see cref="DisposeAsync"/> to tear down the pool.
	/// </summary>
	/// <param name="ct">Cancels the current wait with <see cref="OperationCanceledException"/>.
	/// Pool listeners keep running.</param>
	/// <param name="maxWait">Optional upper bound on the wait. If it elapses
	/// before a connection arrives, returns <c>null</c> — used by idle-timeout
	/// pollers that need to wake and recheck state without disturbing listeners.</param>
	public async ValueTask<TransportStream?> AcceptAsync(CancellationToken ct = default, TimeSpan? maxWait = null)
	{
		if (!_started)
			throw new InvalidOperationException("TransportServer.Start() must be called before AcceptAsync.");

		FillPool();

		// One linked CTS covers both user-cancel and the optional maxWait timer.
		// Its token feeds a TCS-backed sentinel task that races against the pool
		// in Task.WhenAny. We never cancel the pool tasks from here — they're
		// wired to _shutdownCts, which only fires on DisposeAsync.
		using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		if (maxWait.HasValue) waitCts.CancelAfter(maxWait.Value);

		var waitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var reg = waitCts.Token.UnsafeRegister(
			static s => ((TaskCompletionSource<bool>)s!).TrySetResult(true),
			waitTcs);

		var waits = new List<Task>(_pool.Count + 1);
		waits.AddRange(_pool);
		waits.Add(waitTcs.Task);

		var finished = await Task.WhenAny(waits).ConfigureAwait(false);

		if (finished == waitTcs.Task)
		{
			if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
			return null; // maxWait elapsed — caller polls and retries
		}

		var winner = (Task<TransportStream>)finished;
		_pool.Remove(winner);

		// Await first so a faulted pool task surfaces to the caller's accept-loop
		// catch instead of getting tangled with refill logic.
		var conn = await winner.ConfigureAwait(false);

		try
		{
			FillPool();
		}
		catch
		{
			// Refill failed — don't hand back a connection whose follow-up
			// would leak a pool slot. Let the caller see the error.
			await conn.DisposeAsync().ConfigureAwait(false);
			throw;
		}

		return conn;
	}

	public async ValueTask DisposeAsync()
	{
		_shutdownCts.Cancel();

		// Wait for pool tasks to settle. ContinueWith swallows faults so
		// Task.WhenAll doesn't re-throw during shutdown; time-box the drain
		// so a stuck listener can't block disposal.
		if (_pool.Count > 0)
		{
			var drain = Task.WhenAll(_pool.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
			await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);

			// Any pool tasks that managed to complete with a connection before
			// shutdown need explicit disposal — otherwise those pipe instances
			// linger and can block the pipe name on the next daemon start.
			foreach (var task in _pool)
			{
				if (task.IsCompletedSuccessfully)
				{
					try { await task.Result.DisposeAsync().ConfigureAwait(false); }
					catch { }
				}
			}
			_pool.Clear();
		}

		_shutdownCts.Dispose();

		if (_unixListener != null)
		{
			_unixListener.Dispose();
			// Clean up socket file
			try { File.Delete(_address); } catch { }
		}
	}
}

// ── Client (CLI side) ───────────────────────────────────────────────────

/// <summary>
/// Connects to the daemon. Uses NamedPipeClientStream on Windows,
/// Unix domain socket on Linux.
/// </summary>
public static class TransportClient
{
	/// <summary>
	/// Connect to the daemon at <paramref name="address"/>. <paramref name="timeoutMs"/> bounds
	/// the wait for a daemon that is there but busy; when nothing listens at the address this
	/// fails at once (<see cref="TimeoutException"/> on Windows, a socket error on Linux).
	/// <paramref name="awaitServer"/> (Windows): wait out the timeout for one to appear instead.
	/// </summary>
	public static async Task<TransportStream> ConnectAsync(
		string address, int timeoutMs = 5000, CancellationToken ct = default, bool awaitServer = false)
	{
		if (OperatingSystem.IsWindows())
		{
			ct.ThrowIfCancellationRequested();
			if (!awaitServer && !PipeExists(address))
				throw new TimeoutException($"No daemon is listening at {address}");
			return await ConnectWindowsAsync(address, timeoutMs, ct);
		}
		return await ConnectUnixAsync(address, timeoutMs, ct);
	}

	/// <summary>
	/// Whether the pipe has any server instance. NamedPipeClientStream retries a missing pipe
	/// until its timeout, the same as a busy one, so every probe for a daemon that isn't
	/// running took the full timeout. This asks without taking up a connection.
	/// </summary>
	private static bool PipeExists(string address) =>
		WaitNamedPipe(@"\\.\pipe\" + address, 1) || Marshal.GetLastPInvokeError() != ERROR_FILE_NOT_FOUND;

	private const int ERROR_FILE_NOT_FOUND = 2;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WaitNamedPipeW")]
	private static extern bool WaitNamedPipe(string name, int timeoutMs);

	private static async Task<TransportStream> ConnectWindowsAsync(
		string address, int timeoutMs, CancellationToken ct)
	{
		var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous);
		await pipe.ConnectAsync(timeoutMs, ct);
		return new TransportStream(pipe, pipe);
	}

	private static async Task<TransportStream> ConnectUnixAsync(
		string address, int timeoutMs, CancellationToken ct)
	{
		var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		cts.CancelAfter(timeoutMs);

		await socket.ConnectAsync(new UnixDomainSocketEndPoint(address), cts.Token);
		var stream = new NetworkStream(socket, ownsSocket: true);
		return new TransportStream(stream, socket);
	}

	/// <summary>
	/// Check if the daemon is reachable. Cancellation of <paramref name="ct"/> is thrown, not
	/// reported as unreachable: a caller must not take a cancelled probe for a missing daemon.
	/// </summary>
	public static async Task<bool> ProbeAsync(string address, CancellationToken ct = default)
	{
		try
		{
			await using var conn = await ConnectAsync(address, timeoutMs: 1000, ct);
			var reply = await conn.RequestAsync(new PingRequest(), TimeSpan.FromSeconds(5), ct);
			return reply != null;
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch
		{
			return false;
		}
	}
}
