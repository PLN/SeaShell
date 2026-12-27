using System;
using System.Diagnostics;

namespace SeaShell.Bootstrapper;

/// <summary>
/// For the install tests: <c>SEASHELL_INSTALL_FAULT=point[!][@system]</c> makes the install
/// fail at that point, or with <c>!</c> kills it there, as a crash or power loss would.
/// <c>@system</c> applies it to the SYSTEM or root pass only.
/// </summary>
internal static class InstallFault
{
	private static readonly string? s_fault = Environment.GetEnvironmentVariable("SEASHELL_INSTALL_FAULT");

	/// <summary>The pass that runs now is for SYSTEM or root.</summary>
	public static bool SystemPass { get; set; }

	/// <summary>Whether this step has to report a failure.</summary>
	public static bool At(string point)
	{
		if (string.IsNullOrEmpty(s_fault)) return false;
		var fault = s_fault;
		if (fault.EndsWith("@system", StringComparison.Ordinal))
		{
			if (!SystemPass) return false;
			fault = fault[..^"@system".Length];
		}
		var crash = fault.EndsWith('!');
		if (fault.TrimEnd('!') != point) return false;

		Console.Error.WriteLine($"  FAULT INJECTION: {s_fault}");
		Console.Error.Flush();
		if (crash) Process.GetCurrentProcess().Kill();
		return true;
	}
}
