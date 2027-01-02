using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SeaShell.Installer;

/// <summary>
/// The Task Scheduler XML of scheduled scripts: the triggers of repeating schedules, for new
/// jobs and for existing ones, and the update of a job that an older SeaShell wrote.
/// </summary>
public static class ScriptTaskXml
{
	public static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

	private const string LocalTime = "yyyy-MM-dd'T'HH:mm:ss";
	private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
	private static readonly TimeSpan Day = TimeSpan.FromDays(1);

	// ── Triggers ────────────────────────────────────────────────────────

	/// <summary>
	/// The triggers that start a script every <paramref name="every"/> (at most a day), from
	/// <paramref name="start"/> and for <paramref name="window"/> each day; a day or more is
	/// all day. A daily trigger with a repetition loses the whole series when its one daily
	/// start is lost, so only a short interval with a window still uses it.
	/// </summary>
	public static IReadOnlyList<XElement> Repeating(DateTime start, TimeSpan every, TimeSpan window, string enabled = "true")
	{
		var allDay = window >= Day;
		if (every > Hour)
		{
			// One trigger per start. A window includes its end, as a repetition does
			var starts = new List<XElement>();
			for (var at = TimeSpan.Zero; allDay ? at < Day : at <= window; at += every)
				starts.Add(Daily(start + at, enabled));
			return starts;
		}

		if (!allDay)
		{
			var daily = Daily(start, enabled);
			daily.Add(new XElement(Ns + "Repetition",
				new XElement(Ns + "Interval", XmlConvert.ToString(every)),
				new XElement(Ns + "Duration", XmlConvert.ToString(window))));
			return [daily];
		}

		// No Duration: repeats without end. The offset keeps the interval even when the clock changes
		return [new XElement(Ns + "TimeTrigger",
			new XElement(Ns + "Repetition",
				new XElement(Ns + "Interval", XmlConvert.ToString(every))),
			new XElement(Ns + "StartBoundary", new DateTimeOffset(start, TimeZoneInfo.Local.GetUtcOffset(start))
				.ToString(LocalTime + "zzz", CultureInfo.InvariantCulture)),
			new XElement(Ns + "Enabled", enabled))];
	}

	/// <summary>One start a day.</summary>
	public static XElement Daily(DateTime start, string enabled = "true") =>
		new(Ns + "CalendarTrigger",
			new XElement(Ns + "StartBoundary", start.ToString(LocalTime, CultureInfo.InvariantCulture)),
			new XElement(Ns + "Enabled", enabled),
			new XElement(Ns + "ScheduleByDay",
				new XElement(Ns + "DaysInterval", "1")));

	// ── Existing jobs ───────────────────────────────────────────────────

	/// <summary>The programs a job starts, without quotes and with environment variables filled in.</summary>
	public static IReadOnlyList<string> Programs(string xml) =>
		Commands(XDocument.Parse(xml)).Select(Program).ToList();

	/// <summary>
	/// Bring a job up to date: start from <c>current\bin</c> of <paramref name="dataDir"/>, and
	/// replace the daily repetition of older versions. Everything else in the task stays. Null
	/// when there is nothing to change, or when the job doesn't start SeaShell's own
	/// <c>sea.exe</c> or <c>seaw.exe</c>.
	/// </summary>
	public static (string Xml, string Changes)? Update(string xml, string dataDir)
	{
		dataDir = Normal(dataDir);
		var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
		var launcher = new Regex(
			$@"^(?:.+\\seashell|{Regex.Escape(dataDir)})\\(?:v\d+(?:\.\d+)+\\|(?<current>current\\))?bin\\(?<file>seaw?\.exe)$",
			RegexOptions.IgnoreCase);
		var ours = Commands(doc).Select(c => (Element: c, Match: launcher.Match(Program(c)))).Where(c => c.Match.Success).ToList();
		if (ours.Count == 0) return null;

		var changes = new List<string>();
		foreach (var (element, match) in ours)
		{
			if (match.Groups["current"].Success) continue;
			element.Value = $@"{dataDir}\current\bin\{match.Groups["file"].Value}";
			changes.Add($"starts {element.Value} instead of {match.Value}");
		}
		foreach (var old in doc.Root!.Elements(Ns + "Triggers").Elements(Ns + "CalendarTrigger").ToList())
		{
			if (Convert(old) is not { } triggers) continue;
			old.ReplaceWith(triggers);
			changes.Add(triggers[0].Name.LocalName == "TimeTrigger"
				? "repeats without end instead of per day"
				: $"has {triggers.Count} daily start(s) instead of a daily repetition");
		}
		return changes.Count == 0 ? null : (doc.ToString(SaveOptions.DisableFormatting), string.Join("; ", changes));
	}

	/// <summary>The new triggers for a repetition as older versions wrote it; null for any other trigger.</summary>
	private static IReadOnlyList<XElement>? Convert(XElement trigger)
	{
		if (trigger.HasAttributes || !HasOnly(trigger, "StartBoundary", "Enabled", "ScheduleByDay", "Repetition")) return null;
		if (trigger.Element(Ns + "ScheduleByDay") is not { } byDay || !HasOnly(byDay, "DaysInterval")
			|| byDay.Element(Ns + "DaysInterval")?.Value != "1") return null;
		if (trigger.Element(Ns + "Repetition") is not { } repetition || !HasOnly(repetition, "Interval", "Duration", "StopAtDurationEnd")
			|| repetition.Element(Ns + "Interval") is not { } interval
			|| repetition.Element(Ns + "Duration") is not { } duration
			|| (repetition.Element(Ns + "StopAtDurationEnd")?.Value ?? "false") != "false") return null;
		// Exact: an offset or a fraction is not SeaShell's
		if (!DateTime.TryParseExact(trigger.Element(Ns + "StartBoundary")?.Value, LocalTime,
			CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) return null;

		var every = XmlConvert.ToTimeSpan(interval.Value);
		var window = XmlConvert.ToTimeSpan(duration.Value);
		if (every > Day || (every <= Hour && window < Day)) return null;
		return Repeating(start, every, window, trigger.Element(Ns + "Enabled")?.Value ?? "true");
	}

	private static bool HasOnly(XElement element, params string[] names) =>
		element.Elements().All(e => names.Any(n => e.Name == Ns + n));

	private static IEnumerable<XElement> Commands(XDocument doc) =>
		doc.Root!.Elements(Ns + "Actions").Elements(Ns + "Exec").Elements(Ns + "Command");

	private static string Program(XElement command) =>
		Normal(Environment.ExpandEnvironmentVariables(command.Value.Trim().Trim('"')));

	// SEASHELL_DATA may be written as D:/Sea or D:\Sea\
	private static string Normal(string path) =>
		Path.IsPathFullyQualified(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : path;
}
