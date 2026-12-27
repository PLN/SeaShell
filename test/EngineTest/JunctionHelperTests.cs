using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SeaShell.Engine.Tests;

public sealed class JunctionHelperTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory("seashell-junction-test-").FullName;

	public void Dispose()
	{
		try { Directory.Delete(_root, recursive: true); } catch { }
	}

	private string Version(string name)
	{
		var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
		File.WriteAllText(Path.Combine(dir, "name.txt"), name);
		return dir;
	}

	// 'current' was deleted and created again: a sea started in between was not found
	[Fact]
	public async Task Switch_LinkResolvesAtEveryMoment()
	{
		var (a, b, link) = (Version("a"), Version("b"), Path.Combine(_root, "current"));
		JunctionHelper.CreateOrUpdate(link, a);

		using var stop = new CancellationTokenSource();
		var reads = 0;
		var reader = Task.Run(() =>
		{
			for (; !stop.IsCancellationRequested; reads++)
				Assert.Contains(File.ReadAllText(Path.Combine(link, "name.txt")), new[] { "a", "b" });
		});
		for (var i = 0; i < 2000 || Volatile.Read(ref reads) < 100 && !reader.IsCompleted; i++)
			JunctionHelper.CreateOrUpdate(link, i % 2 == 0 ? b : a);
		stop.Cancel();
		await reader;

		JunctionHelper.CreateOrUpdate(link, b);
		Assert.Equal(b, JunctionHelper.ReadTarget(link));
		Assert.Equal(["a", "b", "current"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order());
	}

	[Fact]
	public void Switch_FromATargetThatIsGone()
	{
		var (a, b, link) = (Version("a"), Version("b"), Path.Combine(_root, "current"));
		JunctionHelper.CreateOrUpdate(link, a);
		Directory.Delete(a, recursive: true);
		JunctionHelper.CreateOrUpdate(link, b);
		Assert.Equal("b", File.ReadAllText(Path.Combine(link, "name.txt")));
	}

	[Fact]
	public void RealDirectory_IsRefused()
	{
		var dir = Version("current");
		Assert.Throws<IOException>(() => JunctionHelper.CreateOrUpdate(dir, Version("a")));
		Assert.True(File.Exists(Path.Combine(dir, "name.txt")));
	}
}
