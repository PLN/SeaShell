using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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

	private string BuildLibrary(string name, string source)
	{
		var refDir = ArtifactWriter.FindRefAssemblyDir("Microsoft.NETCore.App.Ref");
		var systemRuntime = refDir != null ? Path.Combine(refDir, "System.Runtime.dll") : typeof(object).Assembly.Location;
		var library = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
			[MetadataReference.CreateFromFile(systemRuntime)],
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "lib")).FullName, $"{name}.dll");
		Assert.True(library.Emit(path).Success);
		return path;
	}

	// //sea_ref only worked for constants: the DLL was not copied to where the script runs,
	// not part of the cache key, and a relative path was looked up in the daemon's directory.
	[Fact]
	public async Task Reference_RunsAndIsRecompiledWhenItChanges()
	{
		var script = Write("reference.cs", """
			//sea_ref lib/MyLib.dll
			//sea_ref System.Net.Http
			Console.WriteLine($"{Lib.Baked} {Lib.Call()}");
			""");

		for (var version = 1; version <= 2; version++)
		{
			BuildLibrary("MyLib", $"public static class Lib {{ public const int Baked = {version}; public static int Call() => {version}; }}");
			Assert.Equal($"{version} {version}", (await RunAsync(script)).StandardOutput.Trim());
		}
		Assert.Contains(Path.Combine(_root, "lib", "MyLib.dll"), _compiler.GetLastResolvedSources(script));
	}

	[Fact]
	public async Task Reference_RenamedFile_Runs()
	{
		File.Move(BuildLibrary("Renamed", "public static class Lib { public static int Call() => 5; }"),
			Path.Combine(_root, "lib", "Renamed.1.2.dll"));
		var script = Write("renamed.cs", "//sea_ref lib/Renamed.1.2.dll\nConsole.WriteLine(Lib.Call());");
		Assert.Equal("5", (await RunAsync(script)).StandardOutput.Trim());
	}

	[Theory]
	[InlineData("MessagePack.dll")]
	[InlineData("MessagePack.9.dll")]
	public async Task Reference_OfAnAssemblyThatIsThereAlready_IsIgnored(string fileName)
	{
		File.Move(BuildLibrary("MessagePack", "namespace MessagePack { public class MessagePackSerializer { } }"),
			Path.Combine(_root, "lib", fileName));
		BuildLibrary("System.Text.Json", "namespace System.Text.Json { public class JsonSerializer { } }");
		var script = Write("duplicate.cs", $"""
			//sea_ref lib/{fileName}
			//sea_ref lib/System.Text.Json.dll
			Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(MessagePack.MessagePackSerializer.Serialize(1).Length));
			""");
		Assert.Equal("1", (await RunAsync(script)).StandardOutput.Trim());
	}

	[Fact]
	public async Task Reference_WithTheNameOfTheScript_Runs_AlsoFromTheCache()
	{
		BuildLibrary("Helper", "public static class Lib { public static int Call() => 5; }");
		var script = Write("Helper.cs", "//sea_ref lib/Helper.dll\nConsole.WriteLine(Lib.Call());");
		Assert.Equal("5", (await RunAsync(script)).StandardOutput.Trim());
		Assert.Equal("5", (await RunAsync(script)).StandardOutput.Trim());
	}

	// "Local.dll" was opened in the current directory, which is the daemon's
	[Fact]
	public void Reference_ThatIsNotFound_IsNotTakenFromTheCurrentDirectory()
	{
		var name = $"Cwd{Guid.NewGuid():N}";
		var stray = Path.Combine(Environment.CurrentDirectory, $"{name}.dll");
		File.Copy(BuildLibrary(name, "public static class Lib { public const int X = 1; }"), stray);
		try
		{
			var script = Write("stray.cs", $"//sea_ref {name}.dll\nConsole.WriteLine(Lib.X);");
			Assert.Contains($"//sea_ref: file not found: {name}.dll", _compiler.Compile(script, []).Error);
		}
		finally { File.Delete(stray); }
	}

	[Fact]
	public void Reference_Missing_IsNamedInTheError()
	{
		var script = Write("missing.cs", "//sea_ref lib/Nope.dll\nConsole.WriteLine(Nope.X);");
		Assert.Contains(Path.Combine(_root, "lib", "Nope.dll"), _compiler.Compile(script, []).Error);
	}

	// They were dropped without a word when a script also had types
	[Theory]
	[InlineData("AssemblyDescription")]
	[InlineData("Desc")]
	public async Task AssemblyAttributes_OfMixedScript_AreKept(string description)
	{
		var script = Write("attributes.cs", $$"""
			using System.Reflection;
			using Desc = System.Reflection.AssemblyDescriptionAttribute;
			[assembly: AssemblyTitle("My title")]
			[assembly: {{description}}("My description")]
			var a = typeof(Program).Assembly;
			Console.WriteLine(a.GetCustomAttribute<AssemblyTitleAttribute>()!.Title);
			Console.WriteLine(a.GetCustomAttribute<AssemblyDescriptionAttribute>()!.Description);
			class Other { }
			""");
		Assert.Equal(["My title", "My description"], (await RunAsync(script)).StandardOutput.Trim().ReplaceLineEndings("\n").Split('\n'));
	}

	// The launcher waited 5 s for the script pipe of a program that had long exited
	[Fact]
	public async Task ProgramWithoutScriptPipe_ReturnsWhenItExits()
	{
		var (shell, option) = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("ComSpec")!, "/c") : ("/bin/sh", "-c");
		var program = new CompiledScript(shell, null, null, null, null, DirectExe: true, Elevated: false, Watch: false, Restart: false);

		var time = System.Diagnostics.Stopwatch.StartNew();
		var result = await new ScriptInvoker().ExecuteAsync(program, [option, "echo done&& exit 3"], null, null, OutputMode.Capture);
		Assert.Equal((3, "done"), (result.ExitCode, result.StandardOutput.Trim()));
		Assert.True(time.Elapsed < TimeSpan.FromSeconds(4), $"took {time.Elapsed}");
	}
}
