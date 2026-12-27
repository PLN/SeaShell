using System;
using System.Collections.Generic;
using MessagePack;

namespace SeaShell.Ipc;

// ── Wire type tags ─────────────────────────────────────────────────────

/// <summary>
/// 1-byte type discriminator on the wire.
/// Format: [4-byte LE length][1-byte MessageType][MessagePack payload]
/// </summary>
public enum MessageType : byte
{
	// Script pipe (launcher ↔ script)
	ScriptInit    = 1,
	ScriptReload  = 2,
	ScriptStop    = 3,
	ScriptExit    = 4,
	ScriptState   = 5,
	HostMessage   = 6,
	ScriptMessage = 7,
	ScriptReloadRequest = 8,
	ConsoleData    = 9,
	ConsoleControl = 10,

	// Daemon protocol (CLI ↔ daemon)
	PingRequest     = 20,
	PingResponse    = 21,
	StopRequest     = 22,
	RunRequest      = 23,
	RunResponse     = 24,
	HotSwapNotify   = 25,
	ReplStartReq    = 26,
	ReplStartResp   = 27,
	ReplEvalReq     = 28,
	ReplEvalResp    = 29,
	RecompileRequest = 30,
	CacheTouchRequest  = 31,
	CacheTouchResponse = 32,

	// Attach protocol (blocked caller ↔ running script)
	AttachHello     = 50,
	AttachMessage   = 51,
	AttachClose     = 52,

	// Elevator protocol (daemon ↔ elevator)
	ElevatorHello   = 40,
	ElevatorAck     = 41,
	SpawnRequest    = 42,
	SpawnResponse   = 43,
}

// ── Type ↔ Tag mapping ─────────────────────────────────────────────────

/// <summary>
/// Bidirectional lookup between CLR types and MessageType wire tags.
/// </summary>
public static class MessageTypeMap
{
	private static readonly Dictionary<Type, MessageType> _typeToTag = new()
	{
		[typeof(ScriptInit)]      = MessageType.ScriptInit,
		[typeof(ScriptReload)]    = MessageType.ScriptReload,
		[typeof(ScriptStop)]      = MessageType.ScriptStop,
		[typeof(ScriptExit)]      = MessageType.ScriptExit,
		[typeof(ScriptState)]     = MessageType.ScriptState,
		[typeof(HostMessage)]     = MessageType.HostMessage,
		[typeof(ScriptMessage)]   = MessageType.ScriptMessage,
		[typeof(ScriptReloadRequest)] = MessageType.ScriptReloadRequest,
		[typeof(ConsoleData)]     = MessageType.ConsoleData,
		[typeof(ConsoleControl)]  = MessageType.ConsoleControl,
		[typeof(PingRequest)]     = MessageType.PingRequest,
		[typeof(PingResponse)]    = MessageType.PingResponse,
		[typeof(StopRequest)]     = MessageType.StopRequest,
		[typeof(RunRequest)]      = MessageType.RunRequest,
		[typeof(RunResponse)]     = MessageType.RunResponse,
		[typeof(HotSwapNotify)]   = MessageType.HotSwapNotify,
		[typeof(ReplStartRequest)]  = MessageType.ReplStartReq,
		[typeof(ReplStartResponse)] = MessageType.ReplStartResp,
		[typeof(ReplEvalRequest)]   = MessageType.ReplEvalReq,
		[typeof(ReplEvalResponse)]  = MessageType.ReplEvalResp,
		[typeof(RecompileRequest)]  = MessageType.RecompileRequest,
		[typeof(CacheTouchRequest)]  = MessageType.CacheTouchRequest,
		[typeof(CacheTouchResponse)] = MessageType.CacheTouchResponse,
		[typeof(AttachHello)]     = MessageType.AttachHello,
		[typeof(AttachMessage)]   = MessageType.AttachMessage,
		[typeof(AttachClose)]     = MessageType.AttachClose,
		[typeof(ElevatorHello)]   = MessageType.ElevatorHello,
		[typeof(ElevatorAck)]     = MessageType.ElevatorAck,
		[typeof(SpawnRequest)]    = MessageType.SpawnRequest,
		[typeof(SpawnResponse)]   = MessageType.SpawnResponse,
	};

	private static readonly Dictionary<MessageType, Type> _tagToType = new();

	static MessageTypeMap()
	{
		foreach (var (type, tag) in _typeToTag)
			_tagToType[tag] = type;
	}

	public static MessageType GetTag<T>() =>
		_typeToTag.TryGetValue(typeof(T), out var tag)
			? tag
			: throw new InvalidOperationException($"No MessageType tag registered for {typeof(T).Name}");

	public static MessageType GetTag(Type type) =>
		_typeToTag.TryGetValue(type, out var tag)
			? tag
			: throw new InvalidOperationException($"No MessageType tag registered for {type.Name}");

	public static Type GetClrType(MessageType tag) =>
		_tagToType.TryGetValue(tag, out var type)
			? type
			: throw new InvalidOperationException($"Unknown MessageType tag: {(byte)tag}");

	public static bool TryGetClrType(MessageType tag, out Type type) =>
		_tagToType.TryGetValue(tag, out type!);
}

// ── Launcher ↔ Script (over the script pipe) ────────────────────────────

/// <summary>Launcher → Script: first message after connection. All context.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptInit(
	string? ScriptPath,
	string? StartDir,
	string[]? Args,
	string[]? Sources,
	Dictionary<string, string>? Packages,
	string[]? Assemblies,
	bool IsConsoleEphemeral,
	int LauncherPid,
	int ReloadCount,
	string? State,
	bool Watch,
	bool Restart = false,
	int RestartCount = 0,
	byte MutexScope = 0,
	bool MutexAttach = false,
	bool WindowMode = false
);

/// <summary>Launcher → Script: hot-swap — save state and shut down.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptReload();

/// <summary>Launcher → Script: clean shutdown.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptStop();

/// <summary>Script → Launcher: process is exiting.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptExit(int ExitCode, int ExitDelay, bool Restart = true);

/// <summary>Script → Launcher: reload state (response to ScriptReload).</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptState(string? Data);

/// <summary>Launcher → Script: application message during execution.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record HostMessage(byte[] Payload, string? Topic);

/// <summary>Script → Launcher: application message during execution.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptMessage(byte[] Payload, string? Topic);

/// <summary>Script → Launcher: script requests to be recompiled and reloaded.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ScriptReloadRequest(string? Reason, bool ClearCache = false);

/// <summary>
/// Relays console stream data over the script pipe when AttachConsole is unavailable.
/// Stream: 0=stdout (script→CLI), 1=stderr (script→CLI), 2=stdin (bidirectional).
/// For stdin: script sends empty Data as a read request; CLI sends back a line.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ConsoleData(byte Stream, byte[] Data);

/// <summary>
/// Relays console property operations (title, colors, cursor, etc.) over the script pipe.
/// Op identifies the operation; Data carries the serialized argument or response.
/// Fire-and-forget ops (set title, set color, clear, etc.) have no response.
/// Request/response ops (get title, get buffer size, read key) block until the CLI replies.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ConsoleControl(byte Op, byte[] Data);

// ── CLI → Daemon ────────────────────────────────────────────────────────

[MessagePackObject(keyAsPropertyName: true)]
public sealed record RunRequest(
	string ScriptPath,
	string[] Args,
	string WorkingDirectory,
	string[] EnvironmentVars,
	int CliPid,
	bool ClearCache = false
);

/// <summary>
/// Daemon → CLI response. Two modes:
///   Normal:   Elevated=false, AssemblyPath set → CLI spawns the process.
///   Elevated: Elevated=true,  ProcessId set    → Elevator already spawned it, CLI just waits.
/// Watch: if true, CLI should keep the connection open for HotSwapNotify messages.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record RunResponse(
	bool Success,
	bool Elevated,
	bool Watch,
	string? AssemblyPath,
	string? DepsJsonPath,
	string? RuntimeConfigPath,
	string? ManifestPath,
	int ProcessId,
	string? Error,
	string? StartupHookPath = null,
	bool DirectExe = false,
	bool Restart = false,
	byte MutexScope = 0,
	bool MutexAttach = false
);

/// <summary>
/// Daemon → CLI push: source file changed, here are new artifacts.
/// CLI should swap the running process.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record HotSwapNotify(
	string AssemblyPath,
	string? DepsJsonPath,
	string? RuntimeConfigPath,
	string? ManifestPath,
	string Reason,
	string? StartupHookPath = null,
	bool DirectExe = false,
	bool Restart = false
);

[MessagePackObject(keyAsPropertyName: true)]
public sealed record PingRequest();

[MessagePackObject(keyAsPropertyName: true)]
public sealed record PingResponse(
	string Version,
	bool IsElevated,
	bool ElevatorConnected,
	int UptimeSeconds,
	int ActiveScripts,
	int Pid = 0,
	int IdleSeconds = 0,
	int IdleTimeoutSeconds = 0,
	string? ElevatorVersion = null,
	int ElevatorUptimeSeconds = 0,
	int ElevatorIdleSeconds = 0
);

[MessagePackObject(keyAsPropertyName: true)]
public sealed record StopRequest();

/// <summary>CLI → Daemon: request immediate recompilation (triggered by script-initiated reload).</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record RecompileRequest(bool ClearCache = false);

/// <summary>
/// CLI → Daemon keep-alive: a script launched from this cache output dir is still
/// running, so the cache sweep must treat the entry as just hit.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record CacheTouchRequest(string OutputDir);

/// <summary>Daemon → CLI: whether the dir is one of the daemon's cache entries.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record CacheTouchResponse(bool Known);

// ── REPL protocol ───────────────────────────────────────────────────

/// <summary>CLI → Daemon: start an interactive REPL session over this connection.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ReplStartRequest(string[] NuGetPackages);

/// <summary>Daemon → CLI: REPL session is ready.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ReplStartResponse(bool Success, string? Error);

/// <summary>CLI → Daemon: evaluate code in the REPL session.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ReplEvalRequest(string Code);

/// <summary>
/// Daemon → CLI: evaluation result.
/// Result is the display string of the return value (null if void/no value).
/// Output is any Console.Write output captured during evaluation.
/// IsComplete indicates whether the code was a complete statement
/// (false = needs more input, e.g., unclosed brace).
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ReplEvalResponse(
	bool Success,
	string? Result,
	string? Output,
	string? Error,
	bool IsComplete
);

// ── Attach protocol (blocked caller ↔ running script) ──────────────────

/// <summary>Client → Server: initial handshake with caller's args and CWD.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record AttachHello(string[] Args, string WorkingDirectory);

/// <summary>Bidirectional: application-level message between attach client and server.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record AttachMessage(byte[] Payload);

/// <summary>Either side: close the attach connection.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record AttachClose(int ExitCode = 0);

// ── Elevator → Daemon (worker registration) ─────────────────────────────

/// <summary>
/// Elevator connects to Daemon and sends this as its first message.
/// The Daemon holds this connection and sends SpawnRequests over it.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ElevatorHello(bool IsElevated, string? Version = null);

/// <summary>Daemon acknowledges the Elevator registration.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record ElevatorAck(bool Accepted, string? Reason);

// ── Daemon → Elevator (over the held connection) ────────────────────────

/// <summary>
/// Daemon asks the Elevator to spawn an already-compiled script as an elevated process.
/// The Elevator does no compilation — it just launches dotnet exec.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record SpawnRequest(
	string AssemblyPath,
	string? DepsJsonPath,
	string? RuntimeConfigPath,
	string[] Args,
	string WorkingDirectory,
	string[] EnvironmentVars,
	int CliPid,
	int AwaitElevatorMs = 0,
	bool DirectExe = false,
	// Environment.TickCount64 after which the daemon must not forward the request to
	// the elevator (0 = no deadline). Set by the CLI so a request it already gave up
	// on is never started late. TickCount64 is monotonic and machine-wide, so CLI and
	// daemon compare the same clock, immune to wall-clock adjustments.
	long ForwardDeadlineTickCount = 0
);

/// <summary>Elevator → Daemon: result of the spawn.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record SpawnResponse(
	bool Success,
	int ProcessId,
	string? Error,
	// On failure: true when the request may have reached the elevator, so the
	// process may be running and the spawn must not be retried.
	bool MayHaveStarted = false
);
