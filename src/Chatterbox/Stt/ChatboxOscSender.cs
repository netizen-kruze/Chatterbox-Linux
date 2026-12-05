using System;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Chatterbox.Stt;

// Sends caption text to VRChat's chatbox over OSC (UDP, localhost only).
// Message layout per the OSC 1.0 spec: address pattern, then a type-tag
// string, then arguments — every string NUL-terminated and zero-padded to a
// four-byte boundary. VRChat's endpoints:
//   /chatbox/input  s T/F T/F   (text, send-immediately, play-sfx)
//   /chatbox/typing T/F         (typing-indicator bubble)
public sealed class ChatboxOscSender : IDisposable
{
    public const int MaxChars = 144; // VRChat chatbox hard cap

    private readonly UdpClient _udp;
    private readonly object _sendGate = new();
    private readonly ChatboxSendClock _clock;

    // Every text send marks `clock` (default: the process-wide one the
    // caption throttle reads — see ChatboxSendClock).
    public ChatboxOscSender(string ip = "127.0.0.1", int port = 9000, ChatboxSendClock? clock = null)
    {
        _udp = new UdpClient();
        _udp.Connect(ip, port);
        _clock = clock ?? ChatboxSendClock.Shared;
    }

    public void SendInput(string text)
    {
        // Immediate send on, notification sound off.
        Send(Packet("/chatbox/input", ",sTF", ChatboxText(text)));
        _clock.MarkSent();
    }

    // What may go in the chatbox: no NUL (it would end the OSC string
    // early) and no other control characters but the line break, no
    // unpaired surrogate halves, and at most MaxChars UTF-16 units — cut
    // before a surrogate pair rather than through it, which would send a
    // replacement glyph.
    internal static string ChatboxText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, MaxChars));
        for (int i = 0; i < text.Length && sb.Length < MaxChars; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) continue;   // unpaired
                if (sb.Length + 2 > MaxChars) break;                                       // would split the pair
                sb.Append(c).Append(text[++i]);
                continue;
            }
            if (char.IsLowSurrogate(c)) continue;                                          // unpaired
            if ((c < ' ' && c != '\n') || c == '\u007F') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public void SendTyping(bool active) =>
        Send(Packet("/chatbox/typing", active ? ",T" : ",F"));

    private void Send(byte[] datagram)
    {
        lock (_sendGate)
        {
            try { _udp.Send(datagram, datagram.Length); }
            catch { /* VRChat not listening — nothing useful to do */ }
        }
    }

    internal static byte[] Packet(string address, string typeTags, string? stringArg = null)
    {
        using var ms = new MemoryStream(64);
        AppendPadded(ms, address);
        AppendPadded(ms, typeTags);
        if (stringArg != null) AppendPadded(ms, stringArg);
        return ms.ToArray();
    }

    // OSC strings: UTF-8 bytes, then NUL padding out to the next multiple of
    // four (an already-aligned string still gets four NULs — the terminator
    // is mandatory).
    private static void AppendPadded(MemoryStream ms, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        ms.Write(utf8, 0, utf8.Length);
        int paddedLength = (utf8.Length + 4) & ~3;
        for (int written = utf8.Length; written < paddedLength; written++)
            ms.WriteByte(0);
    }

    public void Dispose() => _udp.Dispose();
}
