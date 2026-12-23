using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public class CoordinateMapperTests
{
    [Fact]
    public void OneToOne_PassesThroughAndClamps()
    {
        CoordinateMapper.ToRemote(10, 20, 1920, 1080, 1920, 1080, false).Should().Be((10, 20));
        CoordinateMapper.ToRemote(-5, 5000, 1920, 1080, 1920, 1080, false).Should().Be((0, 1079));
    }

    [Fact]
    public void Fit_ScalesUniformlyWithLetterbox()
    {
        // 1000x500 remote in 500x500 view: scale .5, vertical offset 125
        CoordinateMapper.ToRemote(250, 250, 500, 500, 1000, 500, true).Should().Be((500, 250));
        CoordinateMapper.ToRemote(0, 0, 500, 500, 1000, 500, true).Should().Be((0, 0)); // in letterbox -> clamped
        CoordinateMapper.ToRemote(499, 374, 500, 500, 1000, 500, true).Should().Be((998, 498));
    }

    [Fact]
    public void InvalidRemoteSize_ReturnsOrigin() =>
        CoordinateMapper.ToRemote(5, 5, 10, 10, 0, 0, true).Should().Be((0, 0));

    [Fact]
    public void MoveThrottle_AllowsAboutSixtyPerSecond()
    {
        var t = new MoveThrottle(16);
        t.ShouldSend(1000).Should().BeTrue();
        t.ShouldSend(1010).Should().BeFalse();
        t.ShouldSend(1016).Should().BeTrue();
    }
}

public class KeyMapperTests
{
    [Fact]
    public void WinKey_IsExtendedTap()
    {
        var k = KeyMapper.WinKey();
        k.Select(x => x.Down).Should().Equal(true, false);
        k.Should().OnlyContain(x => x.VirtualKey == 0x5B && x.Extended);
    }

    [Fact]
    public void AltTab_HoldsAltAroundTab() =>
        KeyMapper.AltTab().Select(x => (x.VirtualKey, x.Down)).Should()
            .Equal((0x12, true), (0x09, true), (0x09, false), (0x12, false));

    [Fact]
    public void ScanCode_ForLetterA_Is0x1E() => KeyMapper.ScanCode(0x41).Should().Be(0x1E);

    [Theory]
    [InlineData(0, MouseButton.Left)]
    [InlineData(1, MouseButton.Middle)]
    [InlineData(2, MouseButton.Right)]
    [InlineData(3, MouseButton.X1)]
    [InlineData(4, MouseButton.X2)]
    [InlineData(9, MouseButton.None)]
    public void ToButton_Maps(int wpf, MouseButton expected) => KeyMapper.ToButton(wpf).Should().Be(expected);

    [Fact]
    public void Extended_FlagsArrowsNotLetters()
    {
        KeyMapper.IsExtended(0x25).Should().BeTrue();
        KeyMapper.IsExtended(0x41).Should().BeFalse();
    }
}

public class FrameBufferTests
{
    private static DecodedTile Tile(int x, int y, int w, int h, byte v) => new(x, y, w, h, Enumerable.Repeat(v, w * h * 4).ToArray());

    [Fact]
    public void Resize_ReportsChangeOnlyOnce()
    {
        var b = new FrameBuffer();
        b.Resize(4, 4).Should().BeTrue();
        b.Resize(4, 4).Should().BeFalse();
        b.Resize(8, 2).Should().BeTrue();
        b.Stride.Should().Be(32);
    }

    [Fact]
    public void Blit_CopiesRowsAndReturnsDirtyRect()
    {
        var b = new FrameBuffer();
        b.Resize(4, 4);
        var dirty = b.Blit(Tile(1, 1, 2, 2, 9));
        dirty.Should().Be(new PixelRect(1, 1, 2, 2));
        var px = b.Snapshot();
        px[(1 * 4 + 1) * 4].Should().Be(9);
        px[(2 * 4 + 2) * 4 + 3].Should().Be(9);
        px[0].Should().Be(0);
        px[(1 * 4 + 3) * 4].Should().Be(0);
    }

    [Fact]
    public void Blit_ClipsToFrame()
    {
        var b = new FrameBuffer();
        b.Resize(4, 4);
        b.Blit(Tile(3, 3, 3, 3, 7)).Should().Be(new PixelRect(3, 3, 1, 1));
        b.Blit(Tile(-2, -2, 3, 3, 7)).Should().Be(new PixelRect(0, 0, 1, 1));
        b.Blit(Tile(10, 10, 2, 2, 7)).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void Blit_IgnoresShortPixelData()
    {
        var b = new FrameBuffer();
        b.Resize(4, 4);
        b.Blit(new DecodedTile(0, 0, 4, 4, new byte[3])).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void Union_CombinesRects()
    {
        new PixelRect(0, 0, 2, 2).Union(new PixelRect(5, 5, 1, 1)).Should().Be(new PixelRect(0, 0, 6, 6));
        default(PixelRect).Union(new PixelRect(1, 1, 1, 1)).Should().Be(new PixelRect(1, 1, 1, 1));
        new PixelRect(1, 1, 1, 1).Union(default).Should().Be(new PixelRect(1, 1, 1, 1));
    }

    [Fact]
    public void JpegDecoder_DecodesEncodedTile()
    {
        var src = System.Windows.Media.Imaging.BitmapSource.Create(8, 4, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null,
            Enumerable.Repeat((byte)200, 8 * 4 * 3).ToArray(), 8 * 3);
        var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        var tile = new Tile { X = 3, Y = 5, Width = 8, Height = 4, Data = ByteString.CopyFrom(ms.ToArray()) };

        var d = new JpegTileDecoder().Decode(tile);

        (d.X, d.Y, d.Width, d.Height).Should().Be((3, 5, 8, 4));
        d.Bgra.Length.Should().Be(8 * 4 * 4);
        d.Bgra[0].Should().BeInRange(190, 210);
    }
}

public class StreamStatsTests
{
    [Fact]
    public void Measure_ComputesFpsAndBitrateOverWindow()
    {
        var s = new StreamStats(1000);
        for (int i = 0; i < 10; i++) s.OnMessage(i * 100, 1000, true, "jpeg-tiles", 1920, 1080, 70);
        var (fps, bps) = s.Measure(950);
        fps.Should().Be(10);
        bps.Should().Be(10000);
        s.Codec.Should().Be("jpeg-tiles");
        (s.Width, s.Height, s.Quality).Should().Be((1920, 1080, 70));
    }

    [Fact]
    public void Measure_DropsOldSamples()
    {
        var s = new StreamStats(1000);
        s.OnMessage(0, 500, true);
        s.Measure(5000).Should().Be((0, 0));
    }

    [Fact]
    public void Pong_LatencyIsHalfRtt()
    {
        var s = new StreamStats();
        s.LatencyMs.Should().BeNull();
        s.OnPong(100, 160);
        s.LatencyMs.Should().Be(30);
    }
}

public class RebootWatcherTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Reconnects_AfterSessionEndOfflineThenOnlineWithUser()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.None);       // still online, no reconnect
        w.OnSessionEnded().Should().BeTrue();
        w.IsWaiting.Should().BeTrue();
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.None);       // never went offline
        w.OnDeviceStatus(false, false, T0).Should().Be(RebootStep.None);
        w.OnDeviceStatus(true, true, T0.AddMinutes(2)).Should().Be(RebootStep.Reconnect);
        w.OnDeviceStatus(true, true, T0.AddMinutes(3)).Should().Be(RebootStep.None); // only once per attempt
        w.OnStreamStarted();
        w.IsArmed.Should().BeFalse();
    }

    [Fact]
    public void OnlineWithoutUser_ReconnectsToTheLogonScreen()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnSessionEnded();
        w.OnDeviceStatus(false, false, T0);
        w.OnDeviceStatus(true, false, T0.AddMinutes(1)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void NoUserSession_DuringReconnect_WaitsForNextStatusWithUser()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnSessionEnded();
        w.OnDeviceStatus(false, false, T0);
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.Reconnect);
        w.OnSessionEnded(null).Should().BeTrue();                             // relay closed, reason not known yet
        w.OnSessionEnded(RebootWatcher.NoUserSession).Should().BeTrue();
        w.IsArmed.Should().BeTrue();
        w.OnDeviceStatus(true, false, T0.AddSeconds(5)).Should().Be(RebootStep.WaitingForLogon); // no retry loop
        w.OnDeviceStatus(true, true, T0.AddSeconds(10)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void OtherEnd_DuringReconnect_GivesUp()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnSessionEnded();
        w.OnDeviceStatus(false, false, T0);
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.Reconnect);
        w.OnSessionEnded("helper_failed").Should().BeFalse();
        w.IsArmed.Should().BeFalse();
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.None);
    }

    [Fact]
    public void StreamStarted_BeforeReconnect_DoesNotDisarm()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnStreamStarted();                                                  // e.g. the old helper re-sent its monitor list
        w.IsArmed.Should().BeTrue();
    }

    [Fact]
    public void OfflineBeforeSessionEnd_StillWorks()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnDeviceStatus(false, false, T0);
        w.OnSessionEnded();
        w.OnDeviceStatus(true, true, T0.AddMinutes(1)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void Expires_AfterTenMinutes()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnSessionEnded();
        w.OnDeviceStatus(false, false, T0);
        w.IsExpired(T0.AddMinutes(11)).Should().BeTrue();
        w.OnDeviceStatus(true, true, T0.AddMinutes(11)).Should().Be(RebootStep.None);
    }

    [Fact]
    public void AgentOffline_WithoutReboot_ReconnectsWhenTheDeviceIsBack()
    {
        var w = new RebootWatcher();
        w.OnSessionEnded(RebootWatcher.AgentOffline, T0).Should().BeTrue();
        w.IsConnectionLoss.Should().BeTrue();
        w.OnDeviceStatus(true, true, T0.AddMinutes(6)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void PeerDisconnected_ThenOffline_WaitsForTheDevice()
    {
        var w = new RebootWatcher();
        w.OnSessionEnded(RebootWatcher.PeerDisconnected, T0).Should().BeFalse();                    // maybe only a logoff
        w.OnDeviceStatus(false, false, T0.AddSeconds(20)).Should().Be(RebootStep.WaitingForDevice);
        w.OnDeviceStatus(true, true, T0.AddMinutes(2)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void PeerDisconnected_WhileAlreadyOffline_WaitsForTheDevice()
    {
        var w = new RebootWatcher();
        w.OnDeviceStatus(false, false, T0);
        w.OnSessionEnded(RebootWatcher.PeerDisconnected, T0).Should().BeTrue();
        w.OnDeviceStatus(true, true, T0.AddMinutes(2)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void PeerDisconnected_DeviceStaysOnline_DoesNotReconnect_EvenIfItGoesOfflineMuchLater()
    {
        var w = new RebootWatcher();
        w.OnSessionEnded(RebootWatcher.PeerDisconnected, T0);
        w.OnDeviceStatus(true, true, T0.AddSeconds(10)).Should().Be(RebootStep.None);
        w.OnDeviceStatus(false, false, T0.AddMinutes(5)).Should().Be(RebootStep.None);
        w.OnDeviceStatus(true, true, T0.AddMinutes(6)).Should().Be(RebootStep.None);
        w.IsExpired(T0.AddMinutes(20)).Should().BeFalse();
    }

    [Fact]
    public void PeerDisconnected_AfterTheDeviceAlreadyCameBack_ReconnectsOnTheKnownStatus()
    {
        var w = new RebootWatcher();
        w.OnDeviceStatus(false, false, T0);
        w.OnDeviceStatus(true, true, T0.AddSeconds(5));                        // a quick agent restart beats the SessionEnd notice
        w.OnSessionEnded(RebootWatcher.PeerDisconnected, T0.AddSeconds(6)).Should().BeTrue();
        w.IsDeviceBack(T0.AddSeconds(6)).Should().BeTrue();
    }

    [Fact]
    public void AgentOffline_WithoutAnOfflineStatusYet_IsNotBack()
    {
        var w = new RebootWatcher();
        w.OnDeviceStatus(true, true, T0);                                      // stale: the offline push is still on its way
        w.OnSessionEnded(RebootWatcher.AgentOffline, T0.AddSeconds(30)).Should().BeTrue();
        w.IsDeviceBack(T0.AddSeconds(30)).Should().BeFalse();
    }

    [Fact]
    public void Reboot_ManualReconnect_KeepsWaitingForLogon()
    {
        var w = new RebootWatcher();
        w.Arm(T0);
        w.OnSessionEnded();
        w.OnDeviceStatus(false, false, T0);
        w.OnConnected();
        w.OnSessionEnded(RebootWatcher.NoUserSession, T0.AddMinutes(1)).Should().BeTrue();
        w.OnDeviceStatus(true, true, T0.AddMinutes(2)).Should().Be(RebootStep.Reconnect);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("taken_over")]
    [InlineData("closed")]
    public void DeliberateEnd_NeverReconnects(string reason)
    {
        var w = new RebootWatcher();
        w.OnSessionEnded(reason, T0).Should().BeFalse();
        w.OnDeviceStatus(false, false, T0);
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.None);
    }

    [Fact]
    public void ConnectionLost_DuringReconnect_WaitsAgain()
    {
        var w = new RebootWatcher();
        w.OnSessionEnded(RebootWatcher.AgentOffline, T0);
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.Reconnect);
        w.OnSessionEnded(RebootWatcher.AgentOffline, T0.AddMinutes(1)).Should().BeTrue();
        w.OnDeviceStatus(true, true, T0.AddMinutes(2)).Should().Be(RebootStep.Reconnect);
    }

    [Fact]
    public void NotArmed_NeverReconnects()
    {
        var w = new RebootWatcher();
        w.OnSessionEnded().Should().BeFalse();
        w.OnDeviceStatus(false, false, T0);
        w.OnDeviceStatus(true, true, T0).Should().Be(RebootStep.None);
        w.Disarm();
        w.IsExpired(T0.AddHours(1)).Should().BeFalse();
    }
}

public class ClipboardSyncTests
{
    [Fact]
    public void LocalChange_SentOnceAndRemoteEchoSuppressed()
    {
        var c = new ClipboardSync();
        c.OnText("a").Should().Be("a");
        c.OnText("a").Should().BeNull();
        c.OnText("b").Should().Be("b");
        c.OnText("b").Should().BeNull();   // applying remote text must not bounce back
        c.OnText("b").Should().BeNull();
        c.OnText("").Should().BeNull();
        c.OnText(null).Should().BeNull();
    }
}

public class MiscLogicTests
{
    [Fact]
    public void RemotePath_Helpers()
    {
        RemotePath.Combine(@"C:\", "a").Should().Be(@"C:\a");
        RemotePath.Combine(@"C:\x", "a").Should().Be(@"C:\x\a");
        RemotePath.Combine("", "C:").Should().Be("C:");
        RemotePath.FileName(@"C:\x\a.txt").Should().Be("a.txt");
        RemotePath.Parent(@"C:\x\a.txt").Should().Be(@"C:\x");
        RemotePath.Parent(@"C:\x").Should().Be(@"C:\");
        RemotePath.Parent(@"C:\").Should().Be("");
        RemotePath.Relative(@"C:\x", @"C:\x\sub\a.txt").Should().Be(@"sub\a.txt");
        RemotePath.Relative(@"C:\x", @"C:\xy\a.txt").Should().BeNull();
    }

    [Fact]
    public void Backoff_DoublesAndCaps()
    {
        Services.Backoff.Delay(0).Should().Be(TimeSpan.FromSeconds(1));
        Services.Backoff.Delay(3).Should().Be(TimeSpan.FromSeconds(8));
        Services.Backoff.Delay(20).Should().Be(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData("busy", "제어 세션")]
    [InlineData("offline", "오프라인")]
    [InlineData("forbidden", "권한")]
    [InlineData("not_found", "찾을 수")]
    [InlineData("timeout", "응답하지")]
    [InlineData("no_user_session", "로그인한 사용자")]
    [InlineData("weird", "서버말")]
    public void ErrorText_IsKorean(string code, string contains) =>
        Services.ErrorText.ToKorean(new Error { Code = code, Message = "서버말" }).Should().Contain(contains);

    [Theory]
    [InlineData("access_denied")] [InlineData("invalid_path")] [InlineData("io_error")] [InlineData("exists")]
    [InlineData("hash_mismatch")] [InlineData("bad_offset")] [InlineData("unknown_transfer")] [InlineData("too_large")]
    public void ErrorText_FileCodes_AreTranslated(string code) =>
        Services.ErrorText.ToKorean(new Error { Code = code, Message = "english" }).Should().NotContain("english");

    [Theory]
    [InlineData("no_user_session", "로그인한 사용자")] [InlineData("helper_failed", "캡처")] [InlineData("timeout", "응답")]
    [InlineData("peer_disconnected", "끊어")] [InlineData("reboot", "재부팅")] [InlineData("revoked", "폐기")]
    [InlineData("closed", "종료")] [InlineData("zzz", "종료")]
    public void SessionEndReason_IsKorean(string reason, string contains) =>
        Services.ErrorText.SessionEndReason(reason).Should().Contain(contains);

    /// <summary>"revoked" also ends sessions after a group move, fewer rights, a disabled account or a logout.</summary>
    [Fact]
    public void SessionEndReason_Revoked_DoesNotBlameTheDeviceAlone() =>
        Services.ErrorText.SessionEndReason("revoked").Should().Contain("접속 권한").And.Contain("폐기");

    [Fact]
    public void UnknownCodes_AreNotShown()
    {
        Services.ErrorText.SessionEndReason("some_code").Should().NotContain("some_code");
        Services.ErrorText.ToKorean(new Error { Code = "some_code" }).Should().NotContain("some_code");
        Services.ErrorText.ToKorean(new Error { Code = "some_code", Message = "some_code" }).Should().NotContain("some_code");
    }

    [Fact]
    public void ErrorText_Null_HasFallback() => Services.ErrorText.ToKorean(null).Should().NotBeEmpty();
}

public class DeviceRowTests
{
    private static DeviceRow Row(Action<DeviceDto>? tweak = null)
    {
        var d = new DeviceDto
        {
            Id = "1", Name = "PC-A", CustomerId = 1, CustomerName = "ACME",
            Online = false, Permission = "control", Os = "Win10", LoggedInUser = "kim",
            IpAddresses = { "10.0.0.5" },
            Disks = { new DiskDto { Name = "C:\\", TotalBytes = 100, FreeBytes = 25 }, new DiskDto { Name = "D:\\", TotalBytes = 100, FreeBytes = 90 } },
            MemTotalBytes = 200, MemUsedBytes = 50,
        };
        tweak?.Invoke(d);
        return new DeviceRow(d);
    }

    [Fact]
    public void Constructor_ComputesDerivedValues()
    {
        var r = Row();
        r.MemPercent.Should().Be(25);
        r.DiskUsedPercent.Should().Be(75);
        r.IpText.Should().Be("10.0.0.5");
        r.CanControl.Should().BeTrue();
    }

    [Fact]
    public void ApplyStatus_UpdatesLiveFields()
    {
        var r = Row();
        var s = new DeviceStatus { DeviceId = "1", Online = true, LastSeenUnixMs = 1_700_000_000_000 };
        s.ActiveSessions.Add("control:admin");
        s.LastHeartbeat = new Heartbeat { CpuPercent = 42.26, MemTotalBytes = 100, MemUsedBytes = 80, LoggedInUser = "lee", AgentVersion = "1.2.3", Os = "Win11" };
        s.LastHeartbeat.IpAddresses.Add("1.1.1.1");
        s.LastHeartbeat.Disks.Add(new DiskInfo { Name = "C:\\", TotalBytes = 10, FreeBytes = 1 });
        s.LastHeartbeat.Monitors.Add(new MonitorInfo { Index = 0, Width = 1920, Height = 1080, Primary = true });

        r.ApplyStatus(s);

        r.Online.Should().BeTrue();
        r.CpuPercent.Should().Be(42.3);
        r.MemPercent.Should().Be(80);
        r.DiskUsedPercent.Should().Be(90);
        r.LoggedInUser.Should().Be("lee");
        r.AgentVersion.Should().Be("1.2.3");
        r.Os.Should().Be("Win11");
        r.SessionsText.Should().Be("control:admin");
        r.LastSeen.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));
        r.Monitors.Should().ContainSingle().Which.Width.Should().Be(1920);
    }

    [Fact]
    public void ApplyStatus_WithoutHeartbeat_OnlyFlipsOnline()
    {
        var r = Row(d => d.Online = true);
        r.ApplyStatus(new DeviceStatus { DeviceId = "1", Online = false });
        r.Online.Should().BeFalse();
        r.LoggedInUser.Should().Be("kim");
    }

    [Fact]
    public void HardwareConflict_ShowsCloneWarning_FromListAndLiveStatus()
    {
        var r = Row(d => d.HardwareConflict = true);
        r.WarningText.Should().Be(DeviceRow.CloneSuspectedText);
        r.ApplyStatus(new DeviceStatus { DeviceId = "1", Online = true });
        r.WarningText.Should().BeEmpty();
        r.ApplyStatus(new DeviceStatus { DeviceId = "1", Online = true, HardwareConflict = true });
        r.WarningText.Should().Be("복제 의심");
    }

    [Fact]
    public void Percent_HandlesZeroTotal()
    {
        DeviceRow.Percent(5, 0).Should().Be(0);
        DeviceRow.WorstDiskUsed(new[] { (0UL, 0UL) }).Should().Be(0);
    }

    [Fact]
    public void Filter_SearchStatusAndTree()
    {
        var r = Row(d => d.Online = true);
        DeviceFilter.Matches(r, null, StatusFilter.All, null).Should().BeTrue();
        DeviceFilter.Matches(r, "pc-a", StatusFilter.All, null).Should().BeTrue();
        DeviceFilter.Matches(r, "kim 10.0", StatusFilter.All, null).Should().BeTrue();
        DeviceFilter.Matches(r, "nomatch", StatusFilter.All, null).Should().BeFalse();
        DeviceFilter.Matches(Row(), null, StatusFilter.Online, null).Should().BeFalse();
        DeviceFilter.Matches(r, null, StatusFilter.Online, new TreeSelection(1)).Should().BeTrue();
        DeviceFilter.Matches(r, null, StatusFilter.All, new TreeSelection(2)).Should().BeFalse();
        DeviceFilter.Matches(Row(d => d.CustomerId = 0), null, StatusFilter.All, new TreeSelection(0)).Should().BeTrue();

        DeviceFilter.Matches(r, null, StatusFilter.Connected, null).Should().BeFalse();
        r.StatusLabel.Should().Contain("온라인");
        r.SessionsText = "admin(control)";
        r.IsConnected.Should().BeTrue();
        r.StatusLabel.Should().Contain("접속 중");
        DeviceFilter.Matches(r, null, StatusFilter.Connected, null).Should().BeTrue();
        r.Online = false;
        r.IsConnected.Should().BeFalse("an offline PC has no live session");
        r.StatusLabel.Should().Contain("오프라인");
    }
}
