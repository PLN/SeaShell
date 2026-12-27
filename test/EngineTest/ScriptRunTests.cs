using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SeaShell.Engine;
using SeaShell.Invoker;
using Xunit;

namespace SeaShell.Engine.Tests;

/// <summary>Compiled scripts, run as the launcher runs them.</summary>
public sealed class ScriptRunTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), $"seashell-run-test-{Guid.NewGuid():N}");
	private readonly ScriptCompiler _compiler;

	public ScriptRunTests()
	{
		Directory.CreateDirectory(_root);
		_compiler = new ScriptCompiler(Path.Combine(_root, "cache"));
	}

	public void Dispose()
	{
		try { Directory.Delete(_root, recursive: true); } catch { }
	}

	private async Task<ScriptResult> RunAsync(string script, bool ephemeral = false)
	{
		var c = _compiler.Compile(script, Array.Empty<string>());
		Assert.True(c.Success, c.Error);
		var compiled = new CompiledScript(c.AssemblyPath!, c.DepsJsonPath, c.RuntimeConfigPath, c.ManifestPath,
			c.StartupHookPath, c.DirectExe, Elevated: false, Watch: false, Restart: false);
		return await new ScriptInvoker { IsConsoleEphemeral = ephemeral }
			.ExecuteAsync(compiled, Array.Empty<string>(), null, script, OutputMode.Capture);
	}

	private string Write(string name, string source)
	{
		var path = Path.Combine(_root, name);
		File.WriteAllText(path, source);
		return path;
	}

	// VB has no module initializers: scripts never connected to the launcher. They took
	// 5 s longer, had no Sea context, and hung when they used Sea after those 5 s.
	[Fact]
	public async Task VisualBasic_HasSeaContext_AlsoFromTheCache()
	{
		var script = Write("context.vb", """
			Module Program
				Sub Main()
					' Connected before the script's own code, which has not touched Sea yet
					Console.Write(AppDomain.CurrentDomain.GetAssemblies().Any(Function(a) a.GetName().Name = "SeaShell.Script"))
					UseSea()
				End Sub
				<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>
				Sub UseSea()
					Console.WriteLine($"|{Sea.ScriptPath}|{Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS")}|")
				End Sub
			End Module
			""");

		for (var run = 0; run < 2; run++) // compiled, then cached
			Assert.Equal($"True|{script}||", (await RunAsync(script)).StandardOutput.Trim());
	}

	[Fact]
	public async Task ConsoleEphemeral_ReachesTheScript()
	{
		var script = Write("ephemeral.cs", "Console.WriteLine(Sea.IsConsoleEphemeral);");
		Assert.Equal("True", (await RunAsync(script, ephemeral: true)).StandardOutput.Trim());
	}

	// Mixed scripts are compiled as two trees; both must refer to the file as written.
	[Fact]
	public async Task StackTrace_OfMixedScript_HasTheLinesOfTheFile()
	{
		var script = Write("lines.cs", """
			#!/usr/bin/env sea
			using System.Text;

			class Thrower
			{
				public static void Throw() =>
					throw new InvalidOperationException("x"); // line 7
			}

			/* text between */

			#if DEBUG
			record Unused(int A);
			#else
			record Used(int A);
			#endif

			try { Thrower.Throw(); } // line 18
			catch (Exception ex) { Console.WriteLine(ex.StackTrace); }

			#region tail
			file class Local { }
			class UsesLocal { public static string Name => new Local().ToString()!; }
			#endregion
			Console.WriteLine(new Used(1).A + UsesLocal.Name.Length);
			""");

		var output = (await RunAsync(script)).StandardOutput;
		Assert.Contains($"{script}:line 7", output);
		Assert.Contains($"{script}:line 18", output);
	}

	[Fact]
	public void CompileError_InMixedScript_HasTheLineOfTheFile()
	{
		var script = Write("error.cs", "Console.WriteLine(1);\n\nclass A\n{\n\tint x = \"no\";\n}\n\nint y = \"no\";\n");
		var error = _compiler.Compile(script, Array.Empty<string>()).Error!;
		Assert.Contains("error.cs(5,", error);
		Assert.Contains("error.cs(8,", error);
		Assert.DoesNotContain(".types", error);
	}

	// A directive before a member that closes inside it
	[Fact]
	public void MixedScript_ConditionalAcrossAMemberBoundary_Compiles()
	{
		var script = Write("conditional.cs", """
			Console.WriteLine(new X().Y);
			#if DEBUG
			class X {
			#else
			sealed class X {
			#endif
				public int Y = 1;
			}
			Console.WriteLine(2);
			""");
		var result = _compiler.Compile(script, Array.Empty<string>());
		Assert.True(result.Success, result.Error);
	}
}
