using Xunit;
using SeaShell.Installer;

namespace SeaShell.Engine.Tests;

public class TaskPathRefresherTests
{
	[Fact]
	public void RewriteCronLine_replaces_sea_path_unquoted()
	{
		var input = "0 10 * * * cd /home/qd/scripts && /home/qd/.local/share/seashell/bin/sea /home/qd/scripts/backup.cs # seashell:backup";

		var output = TaskPathRefresher.RewriteCronLine(input, "/home/qd/.local/share/seashell/current/bin/sea");

		Assert.NotNull(output);
		Assert.Equal(
			"0 10 * * * cd /home/qd/scripts && /home/qd/.local/share/seashell/current/bin/sea /home/qd/scripts/backup.cs # seashell:backup",
			output);
	}

	[Fact]
	public void RewriteCronLine_replaces_sea_path_quoted_with_spaces()
	{
		var input = "@reboot cd '/home/qd/my scripts' && '/home/qd/old path/sea' '/home/qd/my scripts/boot.cs' # seashell:boot";

		var output = TaskPathRefresher.RewriteCronLine(input, "/home/qd/.local/share/seashell/current/bin/sea");

		Assert.NotNull(output);
		Assert.Contains("&& /home/qd/.local/share/seashell/current/bin/sea ", output);
		Assert.Contains("# seashell:boot", output);
	}

	[Fact]
	public void RewriteCronLine_noop_when_already_current()
	{
		var target = "/home/qd/.local/share/seashell/current/bin/sea";
		var input = $"0 10 * * * cd /scripts && {target} /scripts/backup.cs # seashell:backup";

		var output = TaskPathRefresher.RewriteCronLine(input, target);

		Assert.Null(output);
	}

	[Fact]
	public void RewriteCronLine_returns_null_when_not_tagged()
	{
		var input = "0 10 * * * /usr/bin/something-else /path/script.sh";

		var output = TaskPathRefresher.RewriteCronLine(input, "/any/sea");

		Assert.Null(output);
	}
}
