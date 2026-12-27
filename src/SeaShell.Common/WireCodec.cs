using System;
using System.Buffers;
using System.Collections.Generic;
using MessagePack;

namespace SeaShell.Ipc;

/// <summary>
/// Hand-written MessagePack for the messages of an ordinary script run. Every <c>sea</c> and
/// every script is a new process, and setting up MessagePack's own serializer took longer
/// than the rest of the exchange. The bytes are the same as MessagePack's: a map from
/// property name to value, in declaration order. Unknown names are skipped and missing ones
/// keep their default, so other versions can add properties. WireCodecTests compares
/// this with MessagePack: a property added to one of these messages must be added here.
/// </summary>
internal static class WireCodec
{
	/// <summary>The message as MessagePack, or null for a type that isn't handled here.</summary>
	public static byte[]? TryWrite(object message)
	{
		if (message is not (PingRequest or RunRequest or RunResponse or ScriptInit or ScriptExit))
			return null;

		var buffer = new ArrayBufferWriter<byte>(1024);
		var w = new MessagePackWriter(buffer);
		switch (message)
		{
			case PingRequest:
				w.WriteMapHeader(0);
				break;

			case RunRequest m:
				w.WriteMapHeader(6);
				Write(ref w, nameof(m.ScriptPath), m.ScriptPath);
				Write(ref w, nameof(m.Args), m.Args);
				Write(ref w, nameof(m.WorkingDirectory), m.WorkingDirectory);
				Write(ref w, nameof(m.EnvironmentVars), m.EnvironmentVars);
				Write(ref w, nameof(m.CliPid), m.CliPid);
				Write(ref w, nameof(m.ClearCache), m.ClearCache);
				break;

			case RunResponse m:
				w.WriteMapHeader(14);
				Write(ref w, nameof(m.Success), m.Success);
				Write(ref w, nameof(m.Elevated), m.Elevated);
				Write(ref w, nameof(m.Watch), m.Watch);
				Write(ref w, nameof(m.AssemblyPath), m.AssemblyPath);
				Write(ref w, nameof(m.DepsJsonPath), m.DepsJsonPath);
				Write(ref w, nameof(m.RuntimeConfigPath), m.RuntimeConfigPath);
				Write(ref w, nameof(m.ManifestPath), m.ManifestPath);
				Write(ref w, nameof(m.ProcessId), m.ProcessId);
				Write(ref w, nameof(m.Error), m.Error);
				Write(ref w, nameof(m.StartupHookPath), m.StartupHookPath);
				Write(ref w, nameof(m.DirectExe), m.DirectExe);
				Write(ref w, nameof(m.Restart), m.Restart);
				Write(ref w, nameof(m.MutexScope), m.MutexScope);
				Write(ref w, nameof(m.MutexAttach), m.MutexAttach);
				break;

			case ScriptInit m:
				w.WriteMapHeader(16);
				Write(ref w, nameof(m.ScriptPath), m.ScriptPath);
				Write(ref w, nameof(m.StartDir), m.StartDir);
				Write(ref w, nameof(m.Args), m.Args);
				Write(ref w, nameof(m.Sources), m.Sources);
				Write(ref w, nameof(m.Packages), m.Packages);
				Write(ref w, nameof(m.Assemblies), m.Assemblies);
				Write(ref w, nameof(m.IsConsoleEphemeral), m.IsConsoleEphemeral);
				Write(ref w, nameof(m.LauncherPid), m.LauncherPid);
				Write(ref w, nameof(m.ReloadCount), m.ReloadCount);
				Write(ref w, nameof(m.State), m.State);
				Write(ref w, nameof(m.Watch), m.Watch);
				Write(ref w, nameof(m.Restart), m.Restart);
				Write(ref w, nameof(m.RestartCount), m.RestartCount);
				Write(ref w, nameof(m.MutexScope), m.MutexScope);
				Write(ref w, nameof(m.MutexAttach), m.MutexAttach);
				Write(ref w, nameof(m.WindowMode), m.WindowMode);
				break;

			case ScriptExit m:
				w.WriteMapHeader(3);
				Write(ref w, nameof(m.ExitCode), m.ExitCode);
				Write(ref w, nameof(m.ExitDelay), m.ExitDelay);
				Write(ref w, nameof(m.Restart), m.Restart);
				break;
		}
		w.Flush();
		return buffer.WrittenSpan.ToArray();
	}

	/// <summary>The message in <paramref name="payload"/>, or null for a type that isn't handled here.</summary>
	public static object? TryRead(MessageType type, ReadOnlyMemory<byte> payload)
	{
		var r = new MessagePackReader(payload);
		return type switch
		{
			MessageType.PingRequest => new PingRequest(),
			MessageType.RunRequest => ReadRunRequest(ref r),
			MessageType.RunResponse => ReadRunResponse(ref r),
			MessageType.ScriptInit => ReadScriptInit(ref r),
			MessageType.ScriptExit => ReadScriptExit(ref r),
			_ => null,
		};
	}

	private static RunRequest ReadRunRequest(ref MessagePackReader r)
	{
		var m = new RunRequest(null!, null!, null!, null!, 0);
		for (var n = r.ReadMapHeader(); n > 0; n--)
		{
			switch (r.ReadString())
			{
				case nameof(m.ScriptPath): m = m with { ScriptPath = r.ReadString()! }; break;
				case nameof(m.Args): m = m with { Args = ReadStrings(ref r)! }; break;
				case nameof(m.WorkingDirectory): m = m with { WorkingDirectory = r.ReadString()! }; break;
				case nameof(m.EnvironmentVars): m = m with { EnvironmentVars = ReadStrings(ref r)! }; break;
				case nameof(m.CliPid): m = m with { CliPid = r.ReadInt32() }; break;
				case nameof(m.ClearCache): m = m with { ClearCache = r.ReadBoolean() }; break;
				default: r.Skip(); break;
			}
		}
		return m;
	}

	private static RunResponse ReadRunResponse(ref MessagePackReader r)
	{
		var m = new RunResponse(false, false, false, null, null, null, null, 0, null);
		for (var n = r.ReadMapHeader(); n > 0; n--)
		{
			switch (r.ReadString())
			{
				case nameof(m.Success): m = m with { Success = r.ReadBoolean() }; break;
				case nameof(m.Elevated): m = m with { Elevated = r.ReadBoolean() }; break;
				case nameof(m.Watch): m = m with { Watch = r.ReadBoolean() }; break;
				case nameof(m.AssemblyPath): m = m with { AssemblyPath = r.ReadString() }; break;
				case nameof(m.DepsJsonPath): m = m with { DepsJsonPath = r.ReadString() }; break;
				case nameof(m.RuntimeConfigPath): m = m with { RuntimeConfigPath = r.ReadString() }; break;
				case nameof(m.ManifestPath): m = m with { ManifestPath = r.ReadString() }; break;
				case nameof(m.ProcessId): m = m with { ProcessId = r.ReadInt32() }; break;
				case nameof(m.Error): m = m with { Error = r.ReadString() }; break;
				case nameof(m.StartupHookPath): m = m with { StartupHookPath = r.ReadString() }; break;
				case nameof(m.DirectExe): m = m with { DirectExe = r.ReadBoolean() }; break;
				case nameof(m.Restart): m = m with { Restart = r.ReadBoolean() }; break;
				case nameof(m.MutexScope): m = m with { MutexScope = r.ReadByte() }; break;
				case nameof(m.MutexAttach): m = m with { MutexAttach = r.ReadBoolean() }; break;
				default: r.Skip(); break;
			}
		}
		return m;
	}

	private static ScriptInit ReadScriptInit(ref MessagePackReader r)
	{
		var m = new ScriptInit(null, null, null, null, null, null, false, 0, 0, null, false);
		for (var n = r.ReadMapHeader(); n > 0; n--)
		{
			switch (r.ReadString())
			{
				case nameof(m.ScriptPath): m = m with { ScriptPath = r.ReadString() }; break;
				case nameof(m.StartDir): m = m with { StartDir = r.ReadString() }; break;
				case nameof(m.Args): m = m with { Args = ReadStrings(ref r) }; break;
				case nameof(m.Sources): m = m with { Sources = ReadStrings(ref r) }; break;
				case nameof(m.Packages): m = m with { Packages = ReadMap(ref r) }; break;
				case nameof(m.Assemblies): m = m with { Assemblies = ReadStrings(ref r) }; break;
				case nameof(m.IsConsoleEphemeral): m = m with { IsConsoleEphemeral = r.ReadBoolean() }; break;
				case nameof(m.LauncherPid): m = m with { LauncherPid = r.ReadInt32() }; break;
				case nameof(m.ReloadCount): m = m with { ReloadCount = r.ReadInt32() }; break;
				case nameof(m.State): m = m with { State = r.ReadString() }; break;
				case nameof(m.Watch): m = m with { Watch = r.ReadBoolean() }; break;
				case nameof(m.Restart): m = m with { Restart = r.ReadBoolean() }; break;
				case nameof(m.RestartCount): m = m with { RestartCount = r.ReadInt32() }; break;
				case nameof(m.MutexScope): m = m with { MutexScope = r.ReadByte() }; break;
				case nameof(m.MutexAttach): m = m with { MutexAttach = r.ReadBoolean() }; break;
				case nameof(m.WindowMode): m = m with { WindowMode = r.ReadBoolean() }; break;
				default: r.Skip(); break;
			}
		}
		return m;
	}

	private static ScriptExit ReadScriptExit(ref MessagePackReader r)
	{
		var m = new ScriptExit(0, 0);
		for (var n = r.ReadMapHeader(); n > 0; n--)
		{
			switch (r.ReadString())
			{
				case nameof(m.ExitCode): m = m with { ExitCode = r.ReadInt32() }; break;
				case nameof(m.ExitDelay): m = m with { ExitDelay = r.ReadInt32() }; break;
				case nameof(m.Restart): m = m with { Restart = r.ReadBoolean() }; break;
				default: r.Skip(); break;
			}
		}
		return m;
	}

	private static void Write(ref MessagePackWriter w, string name, string? value) { w.Write(name); w.Write(value); }
	private static void Write(ref MessagePackWriter w, string name, bool value) { w.Write(name); w.Write(value); }
	private static void Write(ref MessagePackWriter w, string name, int value) { w.Write(name); w.Write(value); }

	private static void Write(ref MessagePackWriter w, string name, string[]? values)
	{
		w.Write(name);
		if (values == null) { w.WriteNil(); return; }
		w.WriteArrayHeader(values.Length);
		foreach (var value in values) w.Write(value);
	}

	private static void Write(ref MessagePackWriter w, string name, Dictionary<string, string>? values)
	{
		w.Write(name);
		if (values == null) { w.WriteNil(); return; }
		w.WriteMapHeader(values.Count);
		foreach (var (key, value) in values) Write(ref w, key, value);
	}

	private static string[]? ReadStrings(ref MessagePackReader r)
	{
		if (r.TryReadNil()) return null;
		var values = new string[r.ReadArrayHeader()];
		for (var i = 0; i < values.Length; i++) values[i] = r.ReadString()!;
		return values;
	}

	private static Dictionary<string, string>? ReadMap(ref MessagePackReader r)
	{
		if (r.TryReadNil()) return null;
		var values = new Dictionary<string, string>();
		for (var n = r.ReadMapHeader(); n > 0; n--) values[r.ReadString()!] = r.ReadString()!;
		return values;
	}
}
