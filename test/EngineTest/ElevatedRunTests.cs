using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SeaShell.Invoker;
using SeaShell.Ipc;
using Xunit;

namespace SeaShell.Engine.Tests;

/// <summary>
/// What a run through the elevator is started with, and its output for a captured run:
/// both were lost for scripts started through ScriptHost.
/// </summary>
public class ElevatedRunTests
{
	[Fact]
	public void SpawnRequest_HasTheCallersDirectoryAndVariables()
	{
		var compiled = new CompiledScript("a.dll", null, null, null, "hook.dll", false, Elevated: true, Watch: false, Restart: false);
		var request = ScriptInvoker.BuildSpawnRequest(compiled, ["x"], "the-pipe", "sub",
			new Dictionary<string, string> { ["MINE"] = "a=b", ["SEASHELL_PIPE"] = "not this" });

		Assert.Equal(Path.GetFullPath("sub"), request.WorkingDirectory);
		Assert.Contains("MINE=a=b", request.EnvironmentVars);
		Assert.Contains("DOTNET_STARTUP_HOOKS=hook.dll", request.EnvironmentVars);
		// The elevator applies them in order: the last one counts
		Assert.Equal("SEASHELL_PIPE=the-pipe", request.EnvironmentVars.Last(v => v.StartsWith("SEASHELL_PIPE=")));
	}

	[Fact]
	public void RelayedOutput_KeepsStreamsApartAndLeavesInputRequests()
	{
		var output = new ScriptInvoker.RelayedOutput();
		Assert.True(output.Add(new ConsoleData(0, Encoding.UTF8.GetBytes("out é\n"))));
		Assert.True(output.Add(new ConsoleData(1, Encoding.UTF8.GetBytes("err"))));
		Assert.True(output.Add(new ConsoleData(0, Encoding.UTF8.GetBytes("more"))));
		Assert.False(output.Add(new ConsoleData(2, [])));
		Assert.Equal("out é\nmore", output.Stdout);
		Assert.Equal("err", output.Stderr);
	}
}
