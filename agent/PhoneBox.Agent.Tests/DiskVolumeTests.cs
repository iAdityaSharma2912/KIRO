using PhoneBox.Agent;
using Xunit;

/// <summary>Which mounted volumes the System widgets list on Linux and macOS.</summary>
public sealed class DiskVolumeTests
{
    [Theory]
    [InlineData("/", true)]
    [InlineData("/home", true)]
    [InlineData("/media/miki/Games", true)]          // Ubuntu's udisks mounts
    [InlineData("/run/media/ana/Games", true)]       // Fedora, Arch, openSUSE, Bazzite
    [InlineData("/var/home", true)]                  // Fedora Silverblue / Kinoite, Bazzite
    [InlineData("/var/mnt/storage", true)]
    [InlineData("/var/mnt", true)]                   // a disk mounted at /mnt itself (Silverblue: /mnt -> /var/mnt)
    [InlineData("/var/mntx", false)]
    [InlineData("/mnt/data", true)]
    [InlineData("/data", true)]
    [InlineData("/Volumes/External", true)]          // macOS
    [InlineData("/snap/firefox/7423", false)]
    [InlineData("/boot", false)]
    [InlineData("/var/lib/docker", false)]
    [InlineData("/var", false)]
    [InlineData("/run/user/1000", false)]
    [InlineData("/mnt/c", false)]                    // WSL's Windows drive
    [InlineData("/mnt/wslg/distro", false)]
    [InlineData("/var/homework", false)]
    [InlineData("", false)]
    public void RealVolumesAreListed(string mount, bool listed) => Assert.Equal(listed, SystemMonitor.ListedVolume(mount));
}
