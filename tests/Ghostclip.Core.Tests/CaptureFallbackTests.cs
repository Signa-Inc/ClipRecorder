using Ghostclip.Core;
using Xunit;

namespace Ghostclip.Core.Tests;

public class CaptureFallbackTests
{
    [Fact]
    public void The_first_attempt_is_what_the_user_set_and_the_round_comes_back_to_it()
    {
        var config = new GhostclipConfig();
        Assert.Same(config, CaptureFallback.Apply(config, 0));
        Assert.Same(config, CaptureFallback.Apply(config, CaptureFallback.Count));
    }

    [Fact]
    public void Every_other_attempt_reads_the_screen_or_hands_over_the_frame_another_way()
    {
        var config = new GhostclipConfig();
        var tried = Enumerable.Range(0, CaptureFallback.Count)
            .Select(i => CaptureFallback.Apply(config, i))
            .Select(c => (c.Capture, c.Input))
            .ToList();
        Assert.Equal(CaptureFallback.Count, tried.Distinct().Count());
        Assert.Contains(tried, t => t.Capture == CaptureMethod.GraphicsCapture);
    }
}
