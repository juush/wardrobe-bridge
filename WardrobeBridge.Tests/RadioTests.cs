using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

// RadioStateMachine / RadioState also live in WardrobeBridge.Security (RadioCore.cs).
/// <summary>
/// The TV tablet Radio app's pure logic: the Pyre Radio stream/status constants, the Icecast
/// status-json.xsl parser (now-playing title, listener count, bitrate), the playback state
/// machine (Idle → Connecting → Playing → Stalled → Reconnecting) and the volume/backoff
/// helpers. All pure — no Dalamud or NAudio — so a regression here fails the suite instead of
/// showing up as a silent or mis-labelled Radio card in game.
/// </summary>
public class RadioTests
{
    private const string SampleStatus = """
        {
          "icestats": {
            "admin": "icemaster@localhost",
            "host": "localhost",
            "location": "Earth",
            "server_id": "Icecast 2.4.4",
            "server_name": "Pyre Radio",
            "source": {
              "audio_info": "channels=2;samplerate=44100;bitrate=320",
              "bitrate": 320,
              "channels": 2,
              "genre": "Various",
              "listener_peak": 12,
              "listeners": 5,
              "listenurl": "http://pyre-server:8443/stream",
              "samplerate": 44100,
              "server_description": "Pyre Radio",
              "server_name": "Pyre Radio",
              "server_type": "audio/mpeg",
              "server_url": "https://example.invalid/",
              "stream_start": "Wed, 31 Dec 2026 20:00:00 +0000",
              "title": " - MXEEN - Britney_Songs...",
              "type": "audio/mpeg"
            },
            "stats": { "clients": 8, "listener_peak": 12, "listeners": 5, "server_id": "Icecast 2.4.4" }
          }
        }
        """;

    /// <summary>A station with no title yet (fresh mount) — the UI shows its "—" placeholder.</summary>
    private const string UntitledStatus = """
        { "icestats": { "server_name": "Pyre Radio", "source": { "server_name": "Pyre Radio", "listeners": 0 } } }
        """;

    // ---- Stream/status constants --------------------------------------------------------

    [Fact]
    public void Stream_url_is_the_pyre_radio_icecast_stream()
    {
        Assert.Equal("https://pyre-server.ocelot-pride.ts.net:8443/stream", RadioCore.StreamUrl);
    }

    [Fact]
    public void Status_url_is_the_icecast_status_json()
    {
        Assert.Equal("https://pyre-server.ocelot-pride.ts.net:8443/status-json.xsl", RadioCore.StatusUrl);
    }

    [Fact]
    public void Station_name_and_audio_shape_match_the_stream()
    {
        Assert.Equal("Pyre Radio", RadioCore.StationName);
        Assert.Equal(44100, RadioCore.SampleRate);
        Assert.Equal(2, RadioCore.Channels);
        Assert.Equal(0.8f, RadioCore.DefaultVolume);
    }

    // ---- status-json.xsl parser ---------------------------------------------------------

    [Fact]
    public void Parses_title_listeners_and_bitrate_from_status_json()
    {
        var np = RadioCore.ParseStatus(SampleStatus);
        Assert.NotNull(np);
        Assert.Equal("- MXEEN - Britney_Songs...", np!.Title);
        Assert.Equal("Pyre Radio", np.StationName);
        Assert.Equal(5, np.Listeners);
        Assert.Equal(320, np.Bitrate);
        Assert.Equal(44100, np.SampleRate);
    }

    [Fact]
    public void Parser_accepts_a_source_without_a_title()
    {
        var np = RadioCore.ParseStatus(UntitledStatus);
        Assert.NotNull(np);
        Assert.Equal("", np!.Title);
        Assert.Equal(0, np.Listeners);
        Assert.Null(np.Bitrate);
    }

    [Fact]
    public void Parser_picks_the_station_mount_when_source_is_an_array()
    {
        var json = """
            { "icestats": { "source": [
                { "server_name": "Other Mount", "title": "Wrong", "listeners": 1 },
                { "server_name": "Pyre Radio", "title": "Right", "listeners": 7, "bitrate": 320 }
            ] } }
            """;
        var np = RadioCore.ParseStatus(json);
        Assert.NotNull(np);
        Assert.Equal("Right", np!.Title);
        Assert.Equal(7, np.Listeners);
    }

    [Fact]
    public void Parser_returns_null_for_missing_or_bad_json()
    {
        Assert.Null(RadioCore.ParseStatus(null));
        Assert.Null(RadioCore.ParseStatus(""));
        Assert.Null(RadioCore.ParseStatus("not json"));
        Assert.Null(RadioCore.ParseStatus("{}"));
        Assert.Null(RadioCore.ParseStatus("""{ "icestats": { } }"""));
    }

    [Fact]
    public void Display_title_falls_back_to_a_dash_when_unknown()
    {
        Assert.Equal("—", RadioCore.DisplayTitle(null));
        Assert.Equal("—", RadioCore.DisplayTitle(new RadioNowPlaying { Title = "   " }));
        Assert.Equal("- MXEEN - Britney_Songs...", RadioCore.DisplayTitle(new RadioNowPlaying { Title = " - MXEEN - Britney_Songs..." }));
    }

    [Fact]
    public void Meta_line_shows_listeners_and_bitrate()
    {
        Assert.Equal("5 listeners · 320 kbps", RadioCore.MetaLine(new RadioNowPlaying { Listeners = 5, Bitrate = 320 }));
        Assert.Equal("1 listener · 320 kbps", RadioCore.MetaLine(new RadioNowPlaying { Listeners = 1, Bitrate = 320 }));
        Assert.Equal("5 listeners", RadioCore.MetaLine(new RadioNowPlaying { Listeners = 5 }));
        Assert.Equal("", RadioCore.MetaLine(null));
    }

    // ---- Volume clamp -------------------------------------------------------------------

    [Theory]
    [InlineData(-1f, 0f)]
    [InlineData(0f, 0f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(1f, 1f)]
    [InlineData(2.5f, 1f)]
    public void Volume_is_clamped_to_0_1(float raw, float expected)
    {
        Assert.Equal(expected, RadioCore.ClampVolume(raw));
    }

    [Fact]
    public void NaN_volume_falls_back_to_the_default()
    {
        Assert.Equal(RadioCore.DefaultVolume, RadioCore.ClampVolume(float.NaN));
    }

    // ---- Backoff ------------------------------------------------------------------------

    [Fact]
    public void Reconnect_backoff_doubles_and_caps()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), RadioCore.BackoffFor(1));
        Assert.Equal(TimeSpan.FromSeconds(2), RadioCore.BackoffFor(2));
        Assert.Equal(TimeSpan.FromSeconds(4), RadioCore.BackoffFor(3));
        Assert.Equal(TimeSpan.FromSeconds(8), RadioCore.BackoffFor(4));
        Assert.Equal(TimeSpan.FromSeconds(16), RadioCore.BackoffFor(5));
        Assert.Equal(TimeSpan.FromSeconds(30), RadioCore.BackoffFor(6));
        Assert.Equal(TimeSpan.FromSeconds(30), RadioCore.BackoffFor(40));
    }

    // ---- State machine ------------------------------------------------------------------

    [Fact]
    public void Starts_idle_and_reads_off_air()
    {
        var m = new RadioStateMachine();
        Assert.Equal(RadioState.Idle, m.State);
        Assert.Equal("Off air", RadioStateMachine.StateLine(m.State));
    }

    [Fact]
    public void Play_goes_idle_connecting_playing()
    {
        var m = new RadioStateMachine();
        Assert.Equal(RadioState.Connecting, m.UserPlay());
        Assert.Equal("Tuning in…", RadioStateMachine.StateLine(m.State));
        Assert.Equal(RadioState.Playing, m.StreamPlaying());
        Assert.Equal("On air", RadioStateMachine.StateLine(m.State));
    }

    [Fact]
    public void Drop_then_reconnect_then_playing_again()
    {
        var m = new RadioStateMachine();
        m.UserPlay();
        m.StreamPlaying();
        Assert.Equal(RadioState.Stalled, m.StreamDropped());
        Assert.Equal("Could not connect", RadioStateMachine.StateLine(m.State));
        Assert.Equal(RadioState.Reconnecting, m.ReconnectScheduled());
        Assert.Equal(1, m.Attempt);
        Assert.Equal("Tuning in…", RadioStateMachine.StateLine(m.State));
        Assert.Equal(RadioState.Playing, m.StreamPlaying());
        Assert.Equal(0, m.Attempt);
    }

    [Fact]
    public void Stop_goes_idle_from_any_state()
    {
        foreach (var step in new[] { 0, 1, 2 })
        {
            var m = new RadioStateMachine();
            if (step >= 1) m.UserPlay();
            if (step >= 2) m.StreamPlaying();
            Assert.Equal(RadioState.Idle, m.UserStop());
        }
    }

    [Fact]
    public void Late_stream_events_after_stop_do_not_resurrect_the_radio()
    {
        var m = new RadioStateMachine();
        m.UserPlay();
        m.StreamPlaying();
        m.UserStop();
        // A Completed/Dropped callback arriving after the user pressed stop must not flip to
        // Playing or Stalled (the "radio comes back after stop" bug).
        Assert.Equal(RadioState.Idle, m.StreamPlaying());
        Assert.Equal(RadioState.Idle, m.StreamDropped());
        Assert.Equal(RadioState.Idle, m.ReconnectScheduled());
    }

    [Fact]
    public void Idle_is_inactive_while_tuning_and_playing_are_active()
    {
        Assert.False(RadioStateMachine.IsActive(RadioState.Idle));
        Assert.True(RadioStateMachine.IsActive(RadioState.Connecting));
        Assert.True(RadioStateMachine.IsActive(RadioState.Playing));
        Assert.True(RadioStateMachine.IsActive(RadioState.Stalled));
        Assert.True(RadioStateMachine.IsActive(RadioState.Reconnecting));
    }
}
