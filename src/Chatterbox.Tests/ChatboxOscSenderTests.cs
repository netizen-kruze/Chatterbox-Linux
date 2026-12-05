using System.Text;
using Chatterbox.Stt;
using Xunit;

namespace Chatterbox.Tests;

// The OSC datagrams VRChat receives, byte for byte: NUL-terminated strings
// padded to four-byte boundaries, type tags, and the boolean tags that
// select "send now, no sound".
public class ChatboxOscSenderTests
{
    [Fact]
    public void ChatboxInputPacketHasSpecLayout()
    {
        var p = ChatboxOscSender.Packet("/chatbox/input", ",sTF", "hi");
        Assert.Equal(28, p.Length);
        Assert.Equal("/chatbox/input", Encoding.ASCII.GetString(p, 0, 14));
        Assert.Equal(new byte[] { 0, 0 }, p[14..16]);            // terminator + pad to 16
        Assert.Equal(",sTF", Encoding.ASCII.GetString(p, 16, 4));
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, p[20..24]);      // aligned strings still get four NULs
        Assert.Equal("hi", Encoding.ASCII.GetString(p, 24, 2));
        Assert.Equal(new byte[] { 0, 0 }, p[26..28]);
    }

    [Fact]
    public void TypingPacketCarriesOnlyTheBooleanTag()
    {
        var on = ChatboxOscSender.Packet("/chatbox/typing", ",T");
        Assert.Equal(20, on.Length);
        Assert.Equal("/chatbox/typing", Encoding.ASCII.GetString(on, 0, 15));
        Assert.Equal(0, on[15]);
        Assert.Equal(",T", Encoding.ASCII.GetString(on, 16, 2));
        Assert.Equal(new byte[] { 0, 0 }, on[18..20]);
    }

    [Fact]
    public void NonAsciiTextIsUtf8()
    {
        var p = ChatboxOscSender.Packet("/x", ",s", "é");
        // "/x" + 2 NULs = 4; ",s" + 2 NULs = 4; "é" is 2 bytes + 2 NULs = 4
        Assert.Equal(12, p.Length);
        Assert.Equal(new byte[] { 0xC3, 0xA9, 0, 0 }, p[8..12]);
    }

    // ── what may go in the chatbox (Codex audit C20) ──

    [Fact]
    public void ControlCharactersAreStripped_LineBreaksKept()
    {
        Assert.Equal("ab\ncd", ChatboxOscSender.ChatboxText("a\0b\ncd\u0007\u007F"));
        Assert.Equal("", ChatboxOscSender.ChatboxText(null));
    }

    [Fact]
    public void TheCapNeverSplitsASurrogatePair()
    {
        const string Emoji = "\U0001F600";
        var straddles = new string('x', ChatboxOscSender.MaxChars - 1) + Emoji;
        var cut = ChatboxOscSender.ChatboxText(straddles);
        Assert.Equal(ChatboxOscSender.MaxChars - 1, cut.Length);
        Assert.False(char.IsHighSurrogate(cut[^1]));
        var fits = new string('x', ChatboxOscSender.MaxChars - 2) + Emoji;
        Assert.Equal(ChatboxOscSender.MaxChars, ChatboxOscSender.ChatboxText(fits).Length);
        // Unpaired halves are dropped.
        Assert.Equal("ab", ChatboxOscSender.ChatboxText("a" + Emoji[0] + "b" + Emoji[1]));
    }
}
