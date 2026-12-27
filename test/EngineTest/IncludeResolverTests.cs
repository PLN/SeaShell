using System.IO;
using SeaShell.Engine;
using Xunit;

namespace EngineTest;

/// <summary>
/// Regression tests for IncludeResolver v0.3 field merge.
/// The bug: IncludeResolver.ResolveRecursive merged WebApp/Elevate/Watch
/// but not Restart/MutexScope/MutexAttach/Window/Console from included files.
/// </summary>
public class IncludeResolverTests
{
	[Fact]
	public void Resolve_MergesRestartFromInclude()
	{
		var dir = CreateTempDir();
		try
		{
			File.WriteAllText(Path.Combine(dir, "main.cs"), "//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "helper.cs"), "//sea_restart\n");

			var resolver = new IncludeResolver();
			var result = resolver.Resolve(Path.Combine(dir, "main.cs"));

			Assert.True(result.Directives.Restart);
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void Resolve_MergesMutexScopeFromInclude()
	{
		var dir = CreateTempDir();
		try
		{
			File.WriteAllText(Path.Combine(dir, "main.cs"), "//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "helper.cs"), "//sea_mutex user\n");

			var resolver = new IncludeResolver();
			var result = resolver.Resolve(Path.Combine(dir, "main.cs"));

			Assert.Equal(2, result.Directives.MutexScope); // 2 = User
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void Resolve_MergesMutexAttachFromInclude()
	{
		var dir = CreateTempDir();
		try
		{
			File.WriteAllText(Path.Combine(dir, "main.cs"), "//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "helper.cs"), "//sea_mutex_attach\n");

			var resolver = new IncludeResolver();
			var result = resolver.Resolve(Path.Combine(dir, "main.cs"));

			Assert.True(result.Directives.MutexAttach);
			Assert.True(result.Directives.MutexScope > 0); // mutex_attach implies mutex
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void Resolve_MergesWindowAndConsoleFromInclude()
	{
		var dir = CreateTempDir();
		try
		{
			File.WriteAllText(Path.Combine(dir, "main.cs"), "//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "helper.cs"), "//sea_window\n//sea_console\n");

			var resolver = new IncludeResolver();
			var result = resolver.Resolve(Path.Combine(dir, "main.cs"));

			Assert.True(result.Directives.Window);
			Assert.True(result.Directives.Console);
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void Resolve_MutexScope_TakesHighest()
	{
		var dir = CreateTempDir();
		try
		{
			File.WriteAllText(Path.Combine(dir, "main.cs"),
				"//sea_mutex session\n//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "helper.cs"), "//sea_mutex system\n");

			var resolver = new IncludeResolver();
			var result = resolver.Resolve(Path.Combine(dir, "main.cs"));

			Assert.Equal(3, result.Directives.MutexScope); // 3 = System (highest wins)
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void Resolve_AllV03Fields_FromInclude()
	{
		var dir = CreateTempDir();
		try
		{
			File.WriteAllText(Path.Combine(dir, "main.cs"), "//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "helper.cs"),
				"//sea_restart\n//sea_mutex user\n//sea_mutex_attach\n//sea_window\n//sea_console\n");

			var resolver = new IncludeResolver();
			var result = resolver.Resolve(Path.Combine(dir, "main.cs"));

			Assert.True(result.Directives.Restart);
			Assert.True(result.Directives.MutexScope >= 2); // mutex_attach may override to system
			Assert.True(result.Directives.MutexAttach);
			Assert.True(result.Directives.Window);
			Assert.True(result.Directives.Console);
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void Resolve_ConcurrentScriptsKeepTheirOwnIncludeDirs()
	{
		// The daemon resolves scripts concurrently on one IncludeResolver. Each script
		// names a different //sea_incdir holding a same-named include.
		var dir = CreateTempDir();
		try
		{
			string MakeScript(string name)
			{
				var lib = Path.Combine(dir, name, "lib");
				var scriptDir = Path.Combine(dir, name, "script");
				Directory.CreateDirectory(lib);
				Directory.CreateDirectory(scriptDir);
				File.WriteAllText(Path.Combine(lib, "shared.cs"), $"// from {name}\n");
				var main = Path.Combine(scriptDir, "main.cs");
				File.WriteAllText(main, $"//sea_incdir {lib}\n//sea_inc shared.cs\n");
				return main;
			}
			var scripts = new[] { MakeScript("a"), MakeScript("b") };

			var resolver = new IncludeResolver();
			var wrong = 0;
			System.Threading.Tasks.Parallel.For(0, 200, i =>
			{
				var name = i % 2 == 0 ? "a" : "b";
				var result = resolver.Resolve(scripts[i % 2]);
				if (!result.Sources.Exists(src => src.Source.Contains($"// from {name}")))
					System.Threading.Interlocked.Increment(ref wrong);
			});

			Assert.Equal(0, wrong);
		}
		finally { Directory.Delete(dir, true); }
	}

	private static string CreateTempDir()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"seashell-test-{System.Guid.NewGuid():N}");
		Directory.CreateDirectory(dir);
		return dir;
	}

	// The daemon resolves includes in a directory of its own
	[Fact]
	public void Resolve_RelativeIncludeDir_IsRelativeToTheScript()
	{
		var dir = CreateTempDir();
		try
		{
			Directory.CreateDirectory(Path.Combine(dir, "shared"));
			File.WriteAllText(Path.Combine(dir, "main.cs"), "//sea_incdir shared\n//sea_inc helper.cs\n");
			File.WriteAllText(Path.Combine(dir, "shared", "helper.cs"), "class Helper { }\n");

			Assert.Equal(2, new IncludeResolver().Resolve(Path.Combine(dir, "main.cs")).Sources.Count);
		}
		finally { Directory.Delete(dir, true); }
	}
}
