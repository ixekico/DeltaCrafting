using DeltaCrafter.Core.L0;
using DeltaCrafter.Core.L1;
using Xunit;

namespace DeltaCrafter.Core.Tests;

public class OcrResampleTests
{
    [Theory]
    [InlineData(0, 0, 23, 17, 23, 17)]
    [InlineData(2, 3, 10, 8, 10, 8)]
    [InlineData(2, 3, 10, 8, 20, 16)]
    [InlineData(2, 3, 10, 8, 15, 12)]
    [InlineData(5, 7, 18, 10, 7, 3)]
    [InlineData(22, 16, 1, 1, 3, 4)]
    public void Cropping_and_scaling_match_the_original_pixel_mapping(
        int cx, int cy, int cw, int ch, int dw, int dh)
    {
        var frame = new CapturedFrame(23, 17, new byte[23 * 17 * 4]);
        new Random(2026).NextBytes(frame.Bgra);
        var expected = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        for (int x = 0; x < dw; x++)
        {
            int sx = cx + x * cw / dw;
            int sy = cy + y * ch / dh;
            Array.Copy(frame.Bgra, 4 * (sy * frame.Width + sx), expected, 4 * (y * dw + x), 4);
        }

        var actual = new byte[expected.Length];
        OcrBrick.NearestResample(frame, cx, cy, cw, ch, dw, dh, actual);
        Assert.Equal(expected, actual);
    }
}
