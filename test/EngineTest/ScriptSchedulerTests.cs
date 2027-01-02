using System;
using System.Linq;
using System.Xml.Linq;
using Xunit;
using SeaShell.Installer;
using SeaShell.Invoker;
using static SeaShell.Invoker.ScriptScheduler;

namespace SeaShell.Engine.Tests;

public class ScriptSchedulerTests
{
	// ── Special triggers ───────────────────────────────────────────

	[Fact]
	public void ParseTiming_Reboot()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "@reboot" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Reboot, spec!.Kind);
	}

	[Fact]
	public void ParseTiming_Logon()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "@logon" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Logon, spec!.Kind);
	}

	// ── Daily ──────────────────────────────────────────────────────

	[Fact]
	public void ParseTiming_Daily_NoTime()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "daily" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Daily, spec!.Kind);
		Assert.Equal(0, spec.Hour);
		Assert.Equal(0, spec.Minute);
	}

	[Fact]
	public void ParseTiming_Daily_WithTime()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "daily", "at", "09:30" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Daily, spec!.Kind);
		Assert.Equal(9, spec.Hour);
		Assert.Equal(30, spec.Minute);
	}

	// ── Hourly ─────────────────────────────────────────────────────

	[Fact]
	public void ParseTiming_Hourly_NoMinute()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "hourly" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Hourly, spec!.Kind);
		Assert.Equal(0, spec.Minute);
	}

	[Fact]
	public void ParseTiming_Hourly_AtMinute()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "hourly", "at", ":15" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Hourly, spec!.Kind);
		Assert.Equal(15, spec.Minute);
	}

	// ── Weekly ─────────────────────────────────────────────────────

	[Fact]
	public void ParseTiming_Weekly_Default()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "weekly" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Weekly, spec!.Kind);
		Assert.Equal(DayOfWeek.Sunday, spec.DaysOfWeek![0]);
		Assert.Equal(0, spec.Hour);
	}

	[Fact]
	public void ParseTiming_Weekly_SingleDay()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "weekly", "on", "mon" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Weekly, spec!.Kind);
		Assert.Single(spec.DaysOfWeek!);
		Assert.Equal(DayOfWeek.Monday, spec.DaysOfWeek![0]);
	}

	[Fact]
	public void ParseTiming_Weekly_SingleDay_WithTime()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "weekly", "on", "mon", "at", "08:00" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Weekly, spec!.Kind);
		Assert.Equal(DayOfWeek.Monday, spec.DaysOfWeek![0]);
		Assert.Equal(8, spec.Hour);
		Assert.Equal(0, spec.Minute);
	}

	[Fact]
	public void ParseTiming_Weekly_MultipleDays()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "weekly", "on", "mon,wed,fri", "at", "08:00" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Weekly, spec!.Kind);
		Assert.Equal(3, spec.DaysOfWeek!.Length);
		Assert.Equal(DayOfWeek.Monday, spec.DaysOfWeek![0]);
		Assert.Equal(DayOfWeek.Wednesday, spec.DaysOfWeek![1]);
		Assert.Equal(DayOfWeek.Friday, spec.DaysOfWeek![2]);
		Assert.Equal(8, spec.Hour);
	}

	[Fact]
	public void ParseTiming_Weekly_MultipleDays_WithInterval()
	{
		var spec = ScriptScheduler.ParseTiming(new[] {
			"weekly", "on", "mon,wed,fri", "every", "5", "minutes", "at", "01:23", "for", "17", "hours"
		});
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Weekly, spec!.Kind);
		Assert.Equal(3, spec.DaysOfWeek!.Length);
		Assert.Equal(5, spec.IntervalValue);
		Assert.True(spec.IntervalMinutes);
		Assert.Equal(1, spec.Hour);
		Assert.Equal(23, spec.Minute);
		Assert.Equal(17, spec.DurationHours);
	}

	// ── Interval ───────────────────────────────────────────────────

	[Fact]
	public void ParseTiming_Every5Minutes()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "every", "5", "minutes" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Interval, spec!.Kind);
		Assert.Equal(5, spec.IntervalValue);
		Assert.True(spec.IntervalMinutes);
	}

	[Fact]
	public void ParseTiming_Every2Hours()
	{
		var spec = ScriptScheduler.ParseTiming(new[] { "every", "2", "hours" });
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Interval, spec!.Kind);
		Assert.Equal(2, spec.IntervalValue);
		Assert.False(spec.IntervalMinutes);
	}

	[Fact]
	public void ParseTiming_Every5Minutes_WithTimeAndDuration()
	{
		var spec = ScriptScheduler.ParseTiming(new[] {
			"every", "5", "minutes", "at", "01:23", "for", "17", "hours"
		});
		Assert.NotNull(spec);
		Assert.Equal(ScheduleKind.Interval, spec!.Kind);
		Assert.Equal(5, spec.IntervalValue);
		Assert.True(spec.IntervalMinutes);
		Assert.Equal(1, spec.Hour);
		Assert.Equal(23, spec.Minute);
		Assert.Equal(17, spec.DurationHours);
	}

	// ── Edge cases ─────────────────────────────────────────────────

	[Fact]
	public void ParseTiming_Empty_ReturnsNull()
	{
		Assert.Null(ScriptScheduler.ParseTiming(Array.Empty<string>()));
	}

	[Fact]
	public void ParseTiming_Unknown_ReturnsNull()
	{
		Assert.Null(ScriptScheduler.ParseTiming(new[] { "biweekly" }));
	}

	// ── Day parsing ────────────────────────────────────────────────

	[Fact]
	public void ParseDays_Numbers()
	{
		var days = ScriptScheduler.ParseDays("1,3,5");
		Assert.NotNull(days);
		Assert.Equal(3, days!.Length);
		Assert.Equal(DayOfWeek.Monday, days[0]);
		Assert.Equal(DayOfWeek.Wednesday, days[1]);
		Assert.Equal(DayOfWeek.Friday, days[2]);
	}

	[Fact]
	public void ParseDays_Invalid_ReturnsNull()
	{
		Assert.Null(ScriptScheduler.ParseDays("xyz"));
	}

	// ── FormatSpec ─────────────────────────────────────────────────

	[Fact]
	public void FormatSpec_DailyAt()
	{
		var spec = new ScheduleSpec(ScheduleKind.Daily, 9, 30);
		Assert.Equal("daily at 09:30", ScriptScheduler.FormatSpec(spec));
	}

	[Fact]
	public void FormatSpec_WeeklyMultipleDays()
	{
		var spec = new ScheduleSpec(ScheduleKind.Weekly, 8, 0,
			new[] { DayOfWeek.Monday, DayOfWeek.Friday });
		Assert.Equal("weekly on mon,fri at 08:00", ScriptScheduler.FormatSpec(spec));
	}

	// Unscheduling job.cs also removed job-daily.cs
	[Theory]
	[InlineData("0 3 * * * cd /s && /b/sea /s/job.cs # seashell:job", true)]
	[InlineData("0 3 * * * cd /s && /b/sea /s/job-daily.cs # seashell:job-daily", false)]
	public void CrontabTag_MatchesTheWholeName(string line, bool expected) =>
		Assert.Equal(expected, ScriptScheduler.HasTag(line, "# seashell:job"));

	// Task Scheduler hands the arguments over as one command line
	[Theory]
	[InlineData(@"C:\My Scripts\a b.cs", "\"C:\\My Scripts\\a b.cs\"")]
	[InlineData(@"C:\Scripts\ab.cs", @"C:\Scripts\ab.cs")]
	public void TaskXml_QuotesAScriptPathWithSpaces(string script, string expected)
	{
		var xml = XDocument.Parse(BuildScriptTaskXml("seaw.exe", script, @"C:\", new ScheduleSpec(ScheduleKind.Daily)));
		Assert.Equal(expected, xml.Descendants().Single(e => e.Name.LocalName == "Arguments").Value);
	}

	// ── Windows triggers ───────────────────────────────────────────

	private static XElement[] Triggers(string timing) =>
		XDocument.Parse(BuildScriptTaskXml("seaw.exe", @"C:\a.cs", @"C:\", ParseTiming(timing.Split(' '))!))
			.Descendants(ScriptTaskXml.Ns + "Triggers").Single().Elements().ToArray();

	private static string? Value(XElement trigger, string name) =>
		trigger.Descendants(ScriptTaskXml.Ns + name).SingleOrDefault()?.Value;

	// A daily start that is lost would cost the whole day
	[Theory]
	[InlineData("hourly at :15", "PT1H", "2025-01-01T00:15:00")]
	[InlineData("every 5 minutes", "PT5M", "2025-01-01T00:00:00")]
	public void Triggers_ShortInterval_RepeatsWithoutEnd(string timing, string interval, string start)
	{
		var trigger = Assert.Single(Triggers(timing));
		Assert.Equal("TimeTrigger", trigger.Name.LocalName);
		Assert.Equal(interval, Value(trigger, "Interval"));
		Assert.Null(Value(trigger, "Duration"));
		var boundary = Value(trigger, "StartBoundary")!;
		Assert.Matches(@"[+-]\d\d:\d\d$", boundary);
		Assert.Equal(DateTime.Parse(start), DateTimeOffset.Parse(boundary).LocalDateTime);
	}

	[Theory]
	[InlineData("every 6 hours at 01:00", "01:00 07:00 13:00 19:00")]
	[InlineData("every 5 hours", "00:00 05:00 10:00 15:00 20:00")]
	[InlineData("every 2 hours at 20:00 for 8 hours", "20:00 22:00 00:00 02:00 04:00")]
	[InlineData("every 24 hours at 03:00", "03:00")]
	public void Triggers_LongInterval_HasADailyStartPerRun(string timing, string starts)
	{
		var triggers = Triggers(timing);
		Assert.All(triggers, t => Assert.Equal("1", Value(t, "DaysInterval")));
		Assert.All(triggers, t => Assert.Null(Value(t, "Interval")));
		Assert.Equal(starts, string.Join(" ", triggers.Select(t => Value(t, "StartBoundary")![11..16])));
	}

	[Fact]
	public void Triggers_ShortIntervalWithWindow_RepeatsEachDay()
	{
		var trigger = Assert.Single(Triggers("every 5 minutes at 01:00 for 8 hours"));
		Assert.Equal("CalendarTrigger", trigger.Name.LocalName);
		Assert.Equal("PT5M", Value(trigger, "Interval"));
		Assert.Equal("PT8H", Value(trigger, "Duration"));
		Assert.Equal("2025-01-01T01:00:00", Value(trigger, "StartBoundary"));
	}

	[Theory]
	[InlineData("every 25 hours", false)]
	[InlineData("every 1441 minutes for 48 hours", false)]
	[InlineData("every 24 hours", true)]
	public void Windows_RefusesMoreThan24Hours(string timing, bool accepted) =>
		Assert.Equal(accepted, WindowsProblem(ParseTiming(timing.Split(' '))!) == null);
}
