using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SeaShell.Engine;
using Xunit;

namespace SeaShell.Engine.Tests;

public sealed class ScriptWatcherTests
{
	// A recompile can bring in files that the script did not use when the watch started
	[Fact]
	public async Task Update_WatchesTheNewFiles_AndStillReportsAChangeAlreadySeen()
	{
		var dir = Directory.CreateTempSubdirectory("seashell-watch-test-").FullName;
		try
		{
			var (first, second) = (Path.Combine(dir, "a.cs"), Path.Combine(dir, "b.cs"));
			File.WriteAllText(first, "1");
			File.WriteAllText(second, "1");

			using var changed = new SemaphoreSlim(0);
			var last = "";
			using var watcher = new ScriptWatcher([first], debounceMs: 500);
			watcher.Changed += file => { last = file; changed.Release(); };

			File.WriteAllText(first, "2");
			await Task.Delay(100);
			watcher.Update([second]);
			Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(10)));
			Assert.Equal(first, last);

			File.WriteAllText(second, "2");
			Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(10)));
			Assert.Equal(second, last);
		}
		finally { Directory.Delete(dir, recursive: true); }
	}
}
