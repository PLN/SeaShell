using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Xml.Linq;

namespace SeaShell.Installer;

/// <summary>A scheduled script in Task Scheduler. <see cref="Xml"/> is its exact definition.</summary>
/// <param name="LastRun">Null when it never ran.</param>
/// <param name="NextRun">Null when no start is planned.</param>
public sealed record ScriptTask(
	string Path, string Xml, bool Enabled, string State,
	DateTime? LastRun, DateTime? NextRun, int LastResult, int MissedRuns);

/// <summary>Why Task Scheduler did not do what was asked.</summary>
public sealed record ScriptTaskError(string Message, bool AccessDenied = false);

/// <summary>
/// The jobs of scheduled scripts, through Task Scheduler's own interface. <c>schtasks</c> loses
/// letters in the XML, can't update without creating, and doesn't tell the missed runs. The
/// daemon, elevator and update tasks stay with <see cref="TaskQuery"/> and <see cref="DaemonTasks"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ScriptTasks
{
	// An update doesn't count as "when the task is created or modified", a trigger added by hand
	private const int TaskUpdate = 4 | 0x20, TaskCreateOrUpdate = 6;
	private const int LogonAsInXml = 0, LogonS4U = 2, LogonInteractiveToken = 3;
	private const int IncludeHidden = 1;

	/// <summary>The scheduled scripts of every user this process may see; null, with the error, when they can't be read.</summary>
	public static IReadOnlyList<ScriptTask>? List(out ScriptTaskError? error, string folder = TaskQuery.Folder)
	{
		error = null;
		try
		{
			dynamic service = Connect();
			dynamic tasks;
			try { tasks = service.GetFolder(folder.TrimEnd('\\')).GetTasks(IncludeHidden); }
			catch (Exception ex) when (ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003))
			{
				return []; // No folder: nothing was ever scheduled
			}

			var result = new List<ScriptTask>();
			foreach (dynamic task in tasks)
			{
				try
				{
					string path = task.Path;
					if (SeaShellTaskNames.KindOf(path) != SeaShellTaskKind.Script) continue;
					result.Add(new ScriptTask(path, (string)task.Xml, (bool)task.Enabled, StateName((int)task.State),
						Time((DateTime)task.LastRunTime), Time((DateTime)task.NextRunTime),
						(int)task.LastTaskResult, (int)task.NumberOfMissedRuns));
				}
				catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { } // removed meanwhile
			}
			return result;
		}
		catch (Exception ex)
		{
			error = ErrorOf(ex);
			return null;
		}
	}

	/// <summary>Register a job, over one of the same name. Null on success.</summary>
	public static ScriptTaskError? CreateOrReplace(string path, string xml) =>
		Register(path, xml, TaskCreateOrUpdate, LogonInteractiveToken);

	/// <summary>Change a job that exists; one that was removed meanwhile does not come back. Null on success.</summary>
	public static ScriptTaskError? Update(string path, string xml)
	{
		// The call decides the logon type, not the XML: a job that runs without its user being
		// logged on would silently become one that doesn't
		switch (XDocument.Parse(xml).Descendants(ScriptTaskXml.Ns + "LogonType").FirstOrDefault()?.Value)
		{
			case "Password" or "InteractiveTokenOrPassword":
				return new ScriptTaskError("it runs with a stored password, which has to be entered again; change it in Task Scheduler");
			case "S4U":
				return Register(path, xml, TaskUpdate, LogonS4U);
			case null: // SYSTEM, another service account or a group
				return Register(path, xml, TaskUpdate, LogonAsInXml);
			default:
				return Register(path, xml, TaskUpdate, LogonInteractiveToken);
		}
	}

	private static ScriptTaskError? Register(string path, string xml, int flags, int logonType)
	{
		try
		{
			dynamic service = Connect();
			service.GetFolder(@"\").RegisterTask(path, xml, flags, null, null, logonType, null);
			return null;
		}
		catch (Exception ex) { return ErrorOf(ex); }
	}

	private static object Connect()
	{
		dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
		service.Connect();
		return service;
	}

	// Its own messages name only the place in the XML, such as "(1,298):Duration:PT2H"
	private static ScriptTaskError ErrorOf(Exception ex) => new(
		ex.Message.Contains("0x") ? ex.Message : $"Task Scheduler refused it: {ex.Message} (0x{ex.HResult:X8})",
		AccessDenied: ex.HResult == unchecked((int)0x80070005));

	// "Never" is a date in 1899 or 1999
	private static DateTime? Time(DateTime time) => time.Year < 2000 ? null : time;

	private static string StateName(int state) => state switch
	{
		1 => "disabled",
		2 => "queued",
		3 => "ready",
		4 => "running",
		_ => "unknown",
	};
}
