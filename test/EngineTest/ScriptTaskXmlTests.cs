using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Xunit;
using SeaShell.Installer;

namespace SeaShell.Engine.Tests;

public class ScriptTaskXmlTests
{
	private const string DataDir = @"C:\Users\qd\AppData\Local\seashell";
	private const string Current = DataDir + @"\current\bin\seaw.exe";
	private const string ByDay = "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>";

	private static string Repetition(string interval, string duration) =>
		$"<Repetition><Interval>{interval}</Interval><Duration>{duration}</Duration></Repetition>";

	private static string Calendar(string content, string start = "2025-03-01T01:00:00") =>
		$"<CalendarTrigger><StartBoundary>{start}</StartBoundary><Enabled>false</Enabled>{content}</CalendarTrigger>";

	private static string Task(string trigger, string command = Current) => $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""{ScriptTaskXml.Ns}"">
  <Triggers>{trigger}</Triggers>
  <Principals><Principal id=""Author""><UserId>{Environment.UserDomainName}\{Environment.UserName}</UserId><LogonType>InteractiveToken</LogonType></Principal></Principals>
  <Settings><Enabled>false</Enabled></Settings>
  <Actions><Exec><Command>{command}</Command><Arguments>""C:\José\job.cs""</Arguments></Exec></Actions>
</Task>";

	private static XElement[] Triggers(string xml) =>
		XDocument.Parse(xml).Descendants(ScriptTaskXml.Ns + "Triggers").Single().Elements().ToArray();

	private static string? Value(XContainer xml, string name) =>
		xml.Descendants(ScriptTaskXml.Ns + name).SingleOrDefault()?.Value;

	// ── Triggers ───────────────────────────────────────────────────

	[Fact]
	public void Update_ShortInterval_RepeatsWithoutEnd()
	{
		var xml = ScriptTaskXml.Update(Task(Calendar(Repetition("PT5M", "P1D") + ByDay)), DataDir)!.Value.Xml;

		var trigger = Assert.Single(Triggers(xml));
		Assert.Equal("TimeTrigger", trigger.Name.LocalName);
		Assert.Equal("PT5M", Value(trigger, "Interval"));
		Assert.Null(Value(trigger, "Duration"));
		Assert.StartsWith("2025-03-01T01:00:00", Value(trigger, "StartBoundary"));
		Assert.Equal("false", Value(trigger, "Enabled"));
		Assert.Null(ScriptTaskXml.Update(xml, DataDir));
	}

	[Theory]
	[InlineData("PT6H", "P1D", "01T01:00 01T07:00 01T13:00 01T19:00")]
	[InlineData("PT6H", "PT12H", "01T01:00 01T07:00 01T13:00")]
	[InlineData("PT10H", "PT20H", "01T01:00 01T11:00 01T21:00")]
	[InlineData("PT24H", "P1D", "01T01:00")]
	public void Update_LongInterval_HasADailyStartPerRun(string interval, string duration, string starts)
	{
		var xml = ScriptTaskXml.Update(Task(Calendar(Repetition(interval, duration) + ByDay)), DataDir)!.Value.Xml;

		var triggers = Triggers(xml);
		Assert.Equal(starts, string.Join(" ", triggers.Select(t => Value(t, "StartBoundary")![8..16])));
		Assert.All(triggers, t => Assert.Equal("false", Value(t, "Enabled")));
		Assert.All(triggers, t => Assert.Null(Value(t, "Interval")));
		Assert.Null(ScriptTaskXml.Update(xml, DataDir));
	}

	public static TheoryData<string> OtherTriggers => new()
	{
		Calendar(Repetition("PT5M", "PT8H") + ByDay), // a short window
		Calendar(ByDay), // plain daily
		Calendar(Repetition("PT5M", "P1D") + "<ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek><Monday /></DaysOfWeek></ScheduleByWeek>"),
		Calendar(Repetition("PT25H", "PT48H") + ByDay),
		// changed by hand
		Calendar(Repetition("PT5M", "P1D") + "<RandomDelay>PT1M</RandomDelay>" + ByDay),
		Calendar("<EndBoundary>2030-01-01T00:00:00</EndBoundary>" + Repetition("PT5M", "P1D") + ByDay),
		Calendar("<Repetition><Interval>PT5M</Interval><Duration>P1D</Duration><StopAtDurationEnd>true</StopAtDurationEnd></Repetition>" + ByDay),
		Calendar(Repetition("PT5M", "P1D") + "<ScheduleByDay><DaysInterval>2</DaysInterval></ScheduleByDay>"),
		Calendar(Repetition("PT5M", "P1D") + ByDay, "2025-03-01T01:00:00+01:00"),
	};

	[Theory]
	[MemberData(nameof(OtherTriggers))]
	public void Update_LeavesOtherTriggers(string trigger) =>
		Assert.Null(ScriptTaskXml.Update(Task(trigger), DataDir));

	// ── Program ────────────────────────────────────────────────────

	[Theory]
	[InlineData(DataDir + @"\v0.6.3.9023\bin\seaw.exe", Current)]
	[InlineData(DataDir + @"\bin\sea.exe", DataDir + @"\current\bin\sea.exe")]
	public void Update_StartsFromCurrent(string command, string expected)
	{
		var xml = XDocument.Parse(ScriptTaskXml.Update(Task(Calendar(ByDay), command), DataDir)!.Value.Xml);
		Assert.Equal(expected, Value(xml, "Command"));
		Assert.Equal("\"C:\\José\\job.cs\"", Value(xml, "Arguments"));
	}

	[Fact]
	public void Update_AcceptsAnotherSpellingOfTheDataDir()
	{
		if (!OperatingSystem.IsWindows()) return;
		var xml = ScriptTaskXml.Update(Task(Calendar(ByDay), @"D:/Sea\v0.6.1.1\bin\seaw.exe"), "D:/Sea/")!.Value.Xml;
		Assert.Equal(@"D:\Sea\current\bin\seaw.exe", Value(XDocument.Parse(xml), "Command"));
	}

	[Theory]
	[InlineData("cmd.exe")]
	[InlineData(@"C:\Tools\seaw.exe")]
	public void Update_LeavesAJobThatStartsSomethingElse(string command) =>
		Assert.Null(ScriptTaskXml.Update(Task(Calendar(Repetition("PT5M", "P1D") + ByDay), command), DataDir));

	// ── The real Task Scheduler ────────────────────────────────────

	[Fact]
	public void RefreshWindows_ConvertsAnExistingJob()
	{
		if (!OperatingSystem.IsWindows()) return;

		var folder = $@"\SeaShellTest-{Guid.NewGuid():N}\";
		var name = $"{Environment.UserName} - jób";
		try
		{
			Assert.Null(ScriptTasks.CreateOrReplace(folder + name,
				Task(Calendar(Repetition("PT5M", "P1D") + ByDay), DataDir + @"\v0.6.3.9023\bin\seaw.exe")));

			var log = new List<string>();
			TaskPathRefresher.RefreshWindows(folder, DataDir, log.Add);
			Assert.Contains("Updated scheduled script 'jób'", Assert.Single(log));

			var job = Assert.Single(ScriptTasks.List(out _, folder)!);
			var xml = XDocument.Parse(job.Xml);
			Assert.False(job.Enabled);
			Assert.Null(job.LastRun);
			Assert.Equal(Current, Value(xml, "Command"));
			Assert.Equal("\"C:\\José\\job.cs\"", Value(xml, "Arguments"));
			Assert.Equal("TimeTrigger", Assert.Single(Triggers(job.Xml)).Name.LocalName);

			// A second install has nothing to do
			TaskPathRefresher.RefreshWindows(folder, DataDir, log.Add);
			Assert.Single(log);
		}
		finally
		{
			dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
			service.Connect();
			try { service.GetFolder(folder.TrimEnd('\\')).DeleteTask(name, 0); } catch { }
			service.GetFolder(@"\").DeleteFolder(folder.Trim('\\'), 0);
		}
	}
}
