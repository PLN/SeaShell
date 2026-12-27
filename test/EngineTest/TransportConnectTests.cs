using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Tasks;
using SeaShell.Protocol;
using Xunit;

namespace SeaShell.Engine.Tests;

/// <summary>
/// Windows retries a missing pipe until the connect timeout, just like a busy one. A
/// daemon that isn't there must be reported at once; one that is busy must be waited for.
/// </summary>
public class TransportConnectTests
{
	private static string UnusedAddress() =>
		TransportEndpoint.GetDaemonAddress($"test{Guid.NewGuid():N}", "0.0.0.1");

	[Fact]
	public async Task Connect_NothingListening_FailsWithoutWaitingOutTheTimeout()
	{
		var sw = Stopwatch.StartNew();
		await Assert.ThrowsAnyAsync<Exception>(() => TransportClient.ConnectAsync(UnusedAddress(), timeoutMs: 20_000));
		Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
	}

	[Fact]
	public async Task Connect_BusyPipe_WaitsForAnInstance()
	{
		if (!OperatingSystem.IsWindows()) return;

		var address = UnusedAddress();
		NamedPipeServerStream Listen() => new(address, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
		await using var first = Listen();
		await using var holder = await TransportClient.ConnectAsync(address);
		await first.WaitForConnectionAsync();

		var waiting = TransportClient.ConnectAsync(address, timeoutMs: 20_000);
		await Task.Delay(300);
		Assert.False(waiting.IsCompleted);

		await using var second = Listen();
		await using var connected = await waiting;
	}
}
