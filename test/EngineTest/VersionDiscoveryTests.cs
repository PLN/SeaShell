using System;
using System.IO;
using Xunit;

namespace EngineTest;

public class VersionDiscoveryTests
{
	[Fact]
	public void ParseVersionDir_Valid_ReturnsVersion()
	{
		var v = SeaShell.VersionDiscovery.ParseVersionDir("v0.5.0.222");
		Assert.NotNull(v);
		Assert.Equal(new Version(0, 5, 0, 222), v);
	}

	[Fact]
	public void ParseVersionDir_WithoutBuild_ReturnsVersion()
	{
		var v = SeaShell.VersionDiscovery.ParseVersionDir("v1.2.3");
		Assert.NotNull(v);
		Assert.Equal(new Version(1, 2, 3), v);
	}

	[Fact]
	public void ParseVersionDir_WithoutLeadingV_ReturnsNull()
	{
		Assert.Null(SeaShell.VersionDiscovery.ParseVersionDir("0.5.0.222"));
	}

	[Fact]
	public void ParseVersionDir_GibberishReturnsNull()
	{
		Assert.Null(SeaShell.VersionDiscovery.ParseVersionDir("foo"));
		Assert.Null(SeaShell.VersionDiscovery.ParseVersionDir("v"));
		Assert.Null(SeaShell.VersionDiscovery.ParseVersionDir(""));
		Assert.Null(SeaShell.VersionDiscovery.ParseVersionDir("vNext"));
	}

	// An old daemon or elevator ends itself, or is ended, on this answer
	[Fact]
	public void IsRetired_OnlyForAnOlderVersionWithoutItsDaemonMarker()
	{
		var root = Path.Combine(Path.GetTempPath(), $"seashell-retired-{Guid.NewGuid():N}");
		try
		{
			string Install(string version, bool marker)
			{
				var dir = Path.Combine(root, "v" + version);
				Directory.CreateDirectory(dir);
				if (marker) SeaShell.MarkerFile.Write(dir, SeaShell.MarkerFile.DaemonPath, "seashell-daemon");
				return dir;
			}
			Install("0.6.1.1", marker: false);
			Install("0.6.2.1", marker: true);
			Install("0.6.4.1", marker: false); // staged, not active
			Assert.False(SeaShell.VersionDiscovery.IsRetired(root, new Version(0, 6, 1, 1))); // no current: nothing is known

			SeaShell.JunctionHelper.CreateOrUpdate(Path.Combine(root, "current"), Install("0.6.3.1", marker: true));
			Assert.True(SeaShell.VersionDiscovery.IsRetired(root, new Version(0, 6, 1, 1)));
			Assert.False(SeaShell.VersionDiscovery.IsRetired(root, new Version(0, 6, 2, 1)));
			Assert.False(SeaShell.VersionDiscovery.IsRetired(root, new Version(0, 6, 3, 1)));
			Assert.False(SeaShell.VersionDiscovery.IsRetired(root, new Version(0, 6, 4, 1)));
		}
		finally
		{
			if (Directory.Exists(Path.Combine(root, "current"))) Directory.Delete(Path.Combine(root, "current"));
			Directory.Delete(root, recursive: true);
		}
	}
}
