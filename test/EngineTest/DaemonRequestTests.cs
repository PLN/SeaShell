using System;
using System.Threading;
using System.Threading.Tasks;
using SeaShell.Invoker;
using SeaShell.Ipc;
using SeaShell.Protocol;
using Xunit;

namespace SeaShell.Engine.Tests;

/// <summary>
/// A run asks the daemon directly, without checking first that it is there: null means
/// "look for or start a daemon".
/// </summary>
public class DaemonRequestTests
{
	private static readonly RunRequest Request = new("a.cs", [], ".", [], 0);

	private static string UnusedAddress() =>
		TransportEndpoint.GetDaemonAddress($"test{Guid.NewGuid():N}", "0.0.0.1");

	[Fact]
	public async Task NoDaemon_IsNull() =>
		Assert.Null(await ScriptInvoker.TryRequestAsync(UnusedAddress(), Request, CancellationToken.None));

	// A daemon that is stopping
	[Fact]
	public async Task DaemonThatGoesAwayWithoutAnswering_IsNull()
	{
		var address = UnusedAddress();
		await using var server = new TransportServer(address);
		server.Start();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

		var asking = ScriptInvoker.TryRequestAsync(address, Request, timeout.Token);
		await (await server.AcceptAsync(timeout.Token))!.DisposeAsync();
		Assert.Null(await asking);
	}

	// Its pipe still accepts connections, but nobody reads the request
	[Fact]
	public async Task HungDaemon_IsNull()
	{
		var address = UnusedAddress();
		await using var server = new TransportServer(address);
		server.Start();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

		var asking = ScriptInvoker.TryRequestAsync(address, Request, timeout.Token, hungCheck: TimeSpan.FromSeconds(1));
		await using var connection = await server.AcceptAsync(timeout.Token);
		Assert.Null(await asking.WaitAsync(timeout.Token));
	}

	[Fact]
	public async Task Cancelled_IsNotTakenForNoDaemon()
	{
		var address = UnusedAddress();
		await using var server = new TransportServer(address);
		server.Start();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		using var cts = new CancellationTokenSource();

		var asking = ScriptInvoker.TryRequestAsync(address, Request, cts.Token);
		await using var connection = (await server.AcceptAsync(timeout.Token))!;
		Assert.IsType<RunRequest>((await connection.Channel.ReceiveAsync(timeout.Token))!.Value.Message);
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
	}
}
