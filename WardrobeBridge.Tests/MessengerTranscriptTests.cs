using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class MessengerTranscriptTests
{
    private static ChatMessage Msg(bool outgoing, string body, bool system = false) => new()
    {
        Outgoing = outgoing,
        Body = body,
        System = system,
        AtUtc = DateTime.UtcNow,
    };

    [Fact]
    public void Newest_messages_are_shown_oldest_first_with_the_arrival_last()
    {
        var t = MessengerTranscript.From(new[]
        {
            Msg(true, "hey"), Msg(false, "hello!"), Msg(false, "you around tonight?"),
        });

        Assert.Equal(3, t.Lines.Count);
        Assert.False(t.Lines[0].Outgoing is true && t.Lines[^1].Body != "you around tonight?");
        Assert.Equal(("hey", true), (t.Lines[0].Body, t.Lines[0].Outgoing));
        Assert.Equal(("hello!", false), (t.Lines[1].Body, t.Lines[1].Outgoing));
        Assert.Equal(("you around tonight?", false), (t.Lines[2].Body, t.Lines[2].Outgoing));
        Assert.Equal(0, t.HiddenEarlier);
    }

    [Fact]
    public void Older_messages_beyond_the_window_are_counted_as_hidden()
    {
        var msgs = new List<ChatMessage>();
        for (var i = 1; i <= 9; i++) msgs.Add(Msg(false, "m" + i));

        var t = MessengerTranscript.From(msgs, max: 3);

        Assert.Equal(3, t.Lines.Count);
        Assert.Equal(("m7", "m8", "m9"), (t.Lines[0].Body, t.Lines[1].Body, t.Lines[2].Body));
        Assert.Equal(6, t.HiddenEarlier);
    }

    [Fact]
    public void System_notes_never_appear_and_are_not_hidden_history()
    {
        var t = MessengerTranscript.From(new[]
        {
            Msg(true, "hi"),
            Msg(false, "", system: true),          // empty system note
            Msg(false, "(tell not sent: boom)", system: true),
            Msg(false, "hey again"),
        });

        Assert.Equal(2, t.Lines.Count);
        Assert.Equal("hi", t.Lines[0].Body);
        Assert.Equal("hey again", t.Lines[^1].Body);
        Assert.Equal(0, t.HiddenEarlier);
    }

    [Fact]
    public void No_history_still_shows_the_arrival()
    {
        var t = MessengerTranscript.From(new[] { Msg(false, "first!") });

        Assert.Single(t.Lines);
        Assert.Equal("first!", t.Lines[0].Body);
        Assert.Equal(0, t.HiddenEarlier);
    }

    [Fact]
    public void Empty_conversation_yields_no_lines()
    {
        var t = MessengerTranscript.From(Array.Empty<ChatMessage>());

        Assert.Empty(t.Lines);
        Assert.Equal(0, t.HiddenEarlier);
    }

    [Theory]
    [InlineData("line one\nline two\r\nthree", "line one line two three")]
    [InlineData("  padded  ", "padded")]
    [InlineData("", "")]
    public void Bodies_are_flattened_to_single_lines(string body, string expected)
    {
        Assert.Equal(expected, MessengerTranscript.Flatten(body));
    }

    [Fact]
    public void Very_long_bodies_are_clamped_with_an_ellipsis()
    {
        var body = new string('x', MessengerTranscript.MaxCharsPerLine + 50);

        var flat = MessengerTranscript.Flatten(body);

        Assert.Equal(MessengerTranscript.MaxCharsPerLine + 1, flat.Length);
        Assert.EndsWith("…", flat);
    }

    [Fact]
    public void Blank_messages_are_skipped_entirely()
    {
        var t = MessengerTranscript.From(new[]
        {
            Msg(false, "   "), Msg(true, "\n"), Msg(false, "real"),
        });

        Assert.Single(t.Lines);
        Assert.Equal("real", t.Lines[0].Body);
    }
}
