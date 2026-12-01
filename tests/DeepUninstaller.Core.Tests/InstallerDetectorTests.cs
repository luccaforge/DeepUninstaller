using DeepUninstaller.Core.Monitor;
using Xunit;

namespace DeepUninstaller.Core.Tests;

public class InstallerDetectorTests
{
    [Theory]
    [InlineData("SteamSetup.exe", @"C:\Users\x\Downloads\SteamSetup.exe", "")]
    [InlineData("msiexec.exe", @"C:\Windows\System32\msiexec.exe", @"msiexec.exe /i ""C:\a\app.msi""")]
    [InlineData("setup.exe", @"C:\Users\x\AppData\Local\Temp\is-AB12C.tmp\setup.tmp", "")]
    [InlineData("app.tmp", @"C:\Users\x\AppData\Local\Temp\is-AB12C.tmp\app.tmp", "/SL5=...")]
    [InlineData("Installer.exe", @"D:\jogos\Installer.exe", "")]
    public void DetectsInstallers(string name, string path, string cmd) => Assert.True(InstallerDetector.IsInstaller(name, path, cmd));

    [Theory]
    [InlineData("msiexec.exe", @"C:\Windows\System32\msiexec.exe", "msiexec.exe /V")]
    [InlineData("msiexec.exe", @"C:\Windows\System32\msiexec.exe", @"msiexec.exe /x {GUID}")]
    [InlineData("unins000.exe", @"C:\Program Files\App\unins000.exe", "")]
    [InlineData("SetupHost.exe", @"C:\$WINDOWS.~BT\Sources\SetupHost.exe", "")]
    [InlineData("chrome.exe", @"C:\Program Files\Google\Chrome\chrome.exe", "")]
    [InlineData("DeepUninstaller.exe", @"C:\x\DeepUninstaller.exe", "")]
    public void IgnoresOthers(string name, string path, string cmd) => Assert.False(InstallerDetector.IsInstaller(name, path, cmd));

    [Fact]
    public void LabelUsesMsiNameOrExeStem()
    {
        Assert.Equal("app", InstallerDetector.Label("msiexec.exe", @"msiexec.exe /i ""C:\a\app.msi"""));
        Assert.Equal("SteamSetup", InstallerDetector.Label("SteamSetup.exe", null));
    }
}
