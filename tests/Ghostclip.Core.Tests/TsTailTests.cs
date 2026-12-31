using Ghostclip.Core;
using Xunit;

namespace Ghostclip.Core.Tests;

public class TsTailTests
{
    private static byte[] Packet(bool start, byte streamId)
    {
        var p = new byte[188];
        p[0] = 0x47;
        p[1] = (byte)(start ? 0x41 : 0x01);
        p[3] = 0x10;
        (p[6], p[7]) = ((byte)1, streamId);
        return p;
    }

    [Fact]
    public void The_unfinished_last_video_frame_is_cut_with_what_follows_it()
    {
        byte[] data = [.. Packet(true, 0xE0), .. Packet(false, 0), .. Packet(true, 0xE0), .. Packet(true, 0xC0), .. new byte[50]];
        Assert.Equal(2 * 188, TsTail.CompleteLength(data));
    }

    [Fact]
    public void A_file_with_one_unfinished_frame_is_not_usable()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [.. Packet(true, 0xC0), .. Packet(true, 0xE0), .. Packet(false, 0)]);
            Assert.False(TsTail.CutUnfinishedFrame(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Without_a_video_frame_nothing_is_cut()
    {
        byte[] data = [.. Packet(true, 0xC0), .. Packet(false, 0)];
        Assert.Equal(data.Length, TsTail.CompleteLength(data));
    }
}
