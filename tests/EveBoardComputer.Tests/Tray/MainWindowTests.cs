using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class MainWindowTests
{
    [Fact]
    public void PhonePairing_HasALocalLinkWithoutLanAddresses()
    {
        var (here, phone) = MainWindow.PairingLinks(8790, "one device", []);

        Assert.Equal("http://localhost:8790/#pair=one%20device", here.AbsoluteUri);
        Assert.Null(phone);
        Assert.False(MainWindow.CanOpen(here.AbsoluteUri));
        Assert.True(MainWindow.CanOpen("https://zkillboard.com/kill/1/"));
        Assert.True(MainWindow.CanOpen(Path.GetTempPath()));
    }

    [Fact]
    public void PhonePairing_UsesTheLanAddressForTheQrCode()
    {
        var (here, phone) = MainWindow.PairingLinks(8790, "123456", [("http://192.168.1.4:8790", "local network")]);

        Assert.Equal("http://localhost:8790/#pair=123456", here.AbsoluteUri);
        Assert.Equal("http://192.168.1.4:8790/#pair=123456", phone);
    }
}
