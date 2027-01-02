using WardrobeBridge.Security;
using Xunit;
using S = WardrobeBridge.Security.MpvCore.SupervisorState;
using A = WardrobeBridge.Security.MpvCore.SupervisorAction;

namespace WardrobeBridge.Tests;

/// <summary>
/// PURE libmpv decision layer: the watchdog thresholds and Step() state machine, the option
/// list the player sets before initialize, the log classification and the frame/tick/gap
/// predicates. No native library, no threads — the impure half only executes what these decide.
/// </summary>
public class MpvCoreTests
{
    private static MpvCore.WatchdogFacts Facts(S state,
        bool overdue = false, bool noProgress = false, bool frameStale = false, bool renderStuck = false,
        bool loopGap = false, bool overflow = false, bool errorLog = false, long ms = 0, int failed = 0)
        => new(state, failed, overdue, noProgress, frameStale, renderStuck, loopGap, overflow, errorLog, ms);

    // ---- thresholds are pinned to the research report ---------------------------------------

    [Fact]
    public void Watchdog_thresholds_match_the_report()
    {
        Assert.Equal(15_000, MpvCore.InitDeadlineMs);
        Assert.Equal(15_000, MpvCore.LoadAcceptDeadlineMs);
        Assert.Equal(45_000, MpvCore.FileLoadedDeadlineMs);
        Assert.Equal(3_000, MpvCore.NoProgressMs);
        Assert.Equal(1_500, MpvCore.FrameStaleMs);
        Assert.Equal(2_000, MpvCore.RenderStuckMs);
        Assert.Equal(1_000, MpvCore.EventTickGapMs);
        Assert.Equal(5_000, MpvCore.SuspectGraceMs);
        Assert.Equal(2, MpvCore.MaxFailedRecoveries);
        Assert.Equal(250, MpvCore.RenderWaitMs);
    }

    // ---- Step(): happy path ----------------------------------------------------------------

    [Fact]
    public void A_healthy_player_with_no_bad_facts_stays_healthy()
    {
        var (next, action) = MpvCore.Step(Facts(S.Healthy));
        Assert.Equal(S.Healthy, next);
        Assert.Equal(A.None, action);
    }

    [Fact]
    public void A_disabled_supervisor_does_nothing()
    {
        var (next, action) = MpvCore.Step(Facts(S.Disabled, overflow: true));
        Assert.Equal(S.Disabled, next);
        Assert.Equal(A.None, action);
    }

    [Fact]
    public void Starting_waits_for_the_start_to_land()
    {
        var (next, action) = MpvCore.Step(Facts(S.Starting));
        Assert.Equal(S.Starting, next);
        Assert.Equal(A.None, action);
    }

    [Fact]
    public void Starting_with_an_overdue_command_recovers()
    {
        var (next, action) = MpvCore.Step(Facts(S.Starting, overdue: true));
        Assert.Equal(S.Recovering, next);
        Assert.Equal(A.RestartPlayer, action);
    }

    // ---- Step(): suspect triggers ----------------------------------------------------------

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void Any_suspect_signal_moves_healthy_to_suspect_without_acting
        (bool overdue, bool noProgress, bool frameStale, bool renderStuck)
    {
        var (next, action) = MpvCore.Step(Facts(S.Healthy,
            overdue: overdue, noProgress: noProgress, frameStale: frameStale, renderStuck: renderStuck));
        Assert.Equal(S.Suspect, next);
        Assert.Equal(A.None, action);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_stuck_or_event_loop_gap_is_immediate_suspect(bool renderStuck)
    {
        var f = renderStuck
            ? Facts(S.Healthy, renderStuck: true)
            : Facts(S.Healthy, loopGap: true);
        Assert.Equal((S.Suspect, A.None), MpvCore.Step(f));
    }

    [Fact]
    public void Queue_overflow_is_integrity_loss_and_goes_suspect()
    {
        Assert.Equal((S.Suspect, A.None), MpvCore.Step(Facts(S.Healthy, overflow: true)));
    }

    [Fact]
    public void A_classified_error_log_is_integrity_loss()
    {
        Assert.Equal((S.Suspect, A.None), MpvCore.Step(Facts(S.Healthy, errorLog: true)));
    }

    // ---- Step(): grace + recovery ladder ---------------------------------------------------

    [Fact]
    public void Suspect_holds_during_grace()
    {
        var (next, action) = MpvCore.Step(Facts(S.Suspect, ms: 4_999));
        Assert.Equal(S.Suspect, next);
        Assert.Equal(A.None, action);
    }

    [Fact]
    public void Suspect_after_grace_restarts_once()
    {
        var (next, action) = MpvCore.Step(Facts(S.Suspect, ms: 5_000));
        Assert.Equal(S.Recovering, next);
        Assert.Equal(A.RestartPlayer, action);
    }

    [Fact]
    public void One_failed_recovery_falls_to_audio_only()
    {
        var (next, action) = MpvCore.Step(Facts(S.Suspect, ms: 5_000, failed: 1));
        Assert.Equal(S.AudioOnly, next);
        Assert.Equal(A.EnterAudioOnly, action);
    }

    [Fact]
    public void Two_failed_recoveries_disable_for_the_session()
    {
        var (next, action) = MpvCore.Step(Facts(S.Suspect, ms: 5_000, failed: 2));
        Assert.Equal(S.DisabledForSession, next);
        Assert.Equal(A.DisableForSession, action);
    }

    [Fact]
    public void Disabled_for_session_is_terminal_even_with_bad_facts()
    {
        var (next, action) = MpvCore.Step(Facts(S.DisabledForSession, overflow: true, renderStuck: true));
        Assert.Equal(S.DisabledForSession, next);
        Assert.Equal(A.None, action);
    }

    [Fact]
    public void Audio_only_rests_and_never_escalates()
    {
        Assert.Equal((S.AudioOnly, A.None), MpvCore.Step(Facts(S.AudioOnly, renderStuck: true)));
    }

    [Fact]
    public void Recovering_is_owned_by_the_supervisor()
    {
        Assert.Equal((S.Recovering, A.None), MpvCore.Step(Facts(S.Recovering)));
    }

    [Fact]
    public void After_start_maps_ok_to_healthy_and_failure_to_audio_only()
    {
        Assert.Equal(S.Healthy, MpvCore.AfterStart(true));
        Assert.Equal(S.AudioOnly, MpvCore.AfterStart(false));
    }

    // ---- options list ----------------------------------------------------------------------

    private static string? Value(MpvCore.Option[] list, string name)
    {
        foreach (var o in list) if (o.Name == name) return o.Value;
        return null;
    }

    [Fact]
    public void Options_pin_the_expected_libmpv_settings()
    {
        var list = MpvCore.Options(wineTls: false).ToArray();
        Assert.Equal("libmpv", Value(list, "vo"));
        Assert.Equal("sw-fast", Value(list, "profile"));
        Assert.Equal("no", Value(list, "hwdec"));
        Assert.Equal("no", Value(list, "aid"));          // audio of record stays TwitchAudioService
        Assert.Equal("no", Value(list, "ytdl"));         // we resolve ourselves: never mpv's hook
        Assert.Equal("no", Value(list, "terminal"));
        Assert.Equal("yes", Value(list, "idle"));
        Assert.Equal("no", Value(list, "keep-open"));
        Assert.Equal("all=warn", Value(list, "msg-level"));
        Assert.Equal("yes", Value(list, "audio-fallback-to-null"));
        Assert.Equal("0", Value(list, "video-timing-offset"));
        Assert.Equal(MpvCore.StreamReconnectOptions, Value(list, "stream-lavf-o"));
        Assert.Null(Value(list, "tls-verify"));          // not under native Windows
    }

    [Fact]
    public void Options_add_tls_verify_off_under_wine()
    {
        var list = MpvCore.Options(wineTls: true).ToArray();
        Assert.Equal("no", Value(list, "tls-verify"));
    }

    [Fact]
    public void Stream_reconnect_options_are_pinned()
    {
        Assert.Contains("reconnect=1", MpvCore.StreamReconnectOptions);
        Assert.Contains("reconnect_on_network_error=1", MpvCore.StreamReconnectOptions);
        Assert.Contains("reconnect_delay_max=30", MpvCore.StreamReconnectOptions);
    }

    // ---- predicates ------------------------------------------------------------------------

    [Fact]
    public void Frame_watermark_is_stale_only_after_the_threshold_while_advancing()
    {
        Assert.False(MpvCore.IsFrameStale(nowMs: 1_500, lastFrameAtMs: 0, shouldAdvance: true)); // no watermark yet
        Assert.False(MpvCore.IsFrameStale(nowMs: 2_000, lastFrameAtMs: 1_000, shouldAdvance: true));
        Assert.True(MpvCore.IsFrameStale(nowMs: 3_001, lastFrameAtMs: 1_000, shouldAdvance: true));
        Assert.False(MpvCore.IsFrameStale(nowMs: 99_999, lastFrameAtMs: 1_000, shouldAdvance: false));
    }

    [Fact]
    public void Event_loop_gap_and_render_stuck_predicates()
    {
        Assert.False(MpvCore.IsEventLoopGap(nowMs: 1_500, lastTickAtMs: 0));      // never ticked
        Assert.False(MpvCore.IsEventLoopGap(nowMs: 2_000, lastTickAtMs: 1_000));
        Assert.True(MpvCore.IsEventLoopGap(nowMs: 2_001, lastTickAtMs: 1_000));
        Assert.False(MpvCore.IsRenderStuck(nowMs: 2_500, renderCallStartedAtMs: 0)); // idle
        Assert.True(MpvCore.IsRenderStuck(nowMs: 3_001, renderCallStartedAtMs: 1_000));
    }

    // ---- log classification ----------------------------------------------------------------

    [Theory]
    [InlineData("error", true)]
    [InlineData("fatal", true)]
    [InlineData("warn", false)]
    [InlineData("info", false)]
    [InlineData("v", false)]
    [InlineData(null, false)]
    public void Only_error_and_fatal_levels_count(string? level, bool expected)
    {
        Assert.Equal(expected, MpvCore.IsErrorLevel(level));
    }

    [Fact]
    public void Error_log_taxonomy_names_the_cause()
    {
        Assert.Equal("overflow", MpvCore.ClassifyErrorLog("overflow", "Queue is full"));
        Assert.Equal("init-failed", MpvCore.ClassifyErrorLog("cplayer", "Failed to initialize video output"));
        Assert.Equal("open-failed", MpvCore.ClassifyErrorLog("stream", "Could not open url"));
        Assert.Equal("eof", MpvCore.ClassifyErrorLog("stream", "EOF on read"));
        // A dropped HLS segment is transient: playback reconnects, no integrity loss.
        Assert.Null(MpvCore.ClassifyErrorLog("fd", "Failed to load segment"));
        Assert.Null(MpvCore.ClassifyErrorLog("cplayer", null));
    }

    // ---- render constants ------------------------------------------------------------------

    [Fact]
    public void Software_render_param_types_and_format_are_pinned()
    {
        Assert.Equal(1, MpvCore.ParamApiType);
        Assert.Equal(10, MpvCore.ParamAdvancedControl);
        Assert.Equal(17, MpvCore.ParamSwSize);
        Assert.Equal(18, MpvCore.ParamSwFormat);
        Assert.Equal(19, MpvCore.ParamSwStride);
        Assert.Equal(20, MpvCore.ParamSwPointer);
        Assert.Equal("sw", MpvCore.ApiTypeSoftware);
        Assert.Equal("bgra", MpvCore.SwFormatBgra);
        Assert.Equal(1UL, MpvCore.RenderUpdateFrame);
    }
}
