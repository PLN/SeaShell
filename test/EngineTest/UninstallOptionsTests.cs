using SeaShell.Bootstrapper;
using Xunit;

namespace EngineTest;

/// <summary>Anything uninstall doesn't understand must stop it, not remove the remembered scope.</summary>
public class UninstallOptionsTests
{
	[Theory]
	[InlineData("--sytem")]
	[InlineData("--auto off")]
	[InlineData("--version 0.6.3.291")]
	[InlineData("--version --system --purge")] // the value swallows the scope flag
	public void OptionsWithoutMeaningForUninstall_AreReported(string arguments) =>
		Assert.NotNull(BootstrapperOptions.Parse(("uninstall " + arguments).Split(' ')).NotForUninstall);

	[Theory]
	[InlineData("")]
	[InlineData(" --system --purge --quiet")]
	[InlineData(" --pass user,system --detect elevator --result-file r --log-file l --invoker-sid s --relocated-from 12 --dotnet d")]
	public void OwnAndInternalOptions_AreAccepted(string arguments) =>
		Assert.Null(BootstrapperOptions.Parse(("uninstall" + arguments).Split(' ')).NotForUninstall);
}
