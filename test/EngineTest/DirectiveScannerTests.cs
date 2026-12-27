using System;
using System.IO;
using SeaShell.Invoker;
using Xunit;

namespace SeaShell.Engine.Tests;

public sealed class DirectiveScannerTests : IDisposable
{
	private readonly string _script = Path.Combine(Path.GetTempPath(), $"seashell-scan-{Guid.NewGuid():N}.cs");

	public void Dispose() => File.Delete(_script);

	// The scan stopped at the shebang, so the mutex was silently not taken.
	[Fact]
	public void Scan_DirectiveAfterShebang_IsFound()
	{
		File.WriteAllText(_script, "#!/usr/bin/env sea\n//sea_mutex user\nConsole.WriteLine();\n");
		Assert.Equal(DirectiveScanner.MutexScope.User, DirectiveScanner.Scan(_script).Mutex);
	}
}
