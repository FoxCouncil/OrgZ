// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;
using OrgZ.Helpers;
using SkiaSharp;

namespace OrgZ.Tests;

/// <summary>
/// What a station logo in SVG form comes out as: the size of the picture and the colour at
/// named points of it. <see cref="ImageDecoderTests"/> shows that a picture comes out; this
/// shows that it is the right picture, which is what a new version of the SVG library can change.
/// </summary>
public class SvgRenderingTests
{
    /// <summary>Renders an SVG the way remote artwork is rendered, and decodes the result for reading.</summary>
    private static SKBitmap Render(string svg, int target = 512)
    {
        var png = ImageDecoder.EnsureRasterBytes(Encoding.UTF8.GetBytes(svg), target);
        var bitmap = SKBitmap.Decode(png);
        Assert.NotNull(bitmap);
        return bitmap;
    }

    private static string ColourAt(SKBitmap picture, int x, int y)
    {
        var pixel = picture.GetPixel(x, y);
        return pixel.Alpha == 0 ? "clear" : $"#{pixel.Red:X2}{pixel.Green:X2}{pixel.Blue:X2}" + (pixel.Alpha == 255 ? "" : $" at {pixel.Alpha}");
    }

    [Fact]
    public void Shapes_land_where_the_drawing_puts_them_scaled_to_the_wanted_width()
    {
        // 200 x 100: a red left half, a blue right half, a green disc on the join, a white square moved by a group.
        using var picture = Render("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 100">
              <rect width="100" height="100" fill="#ff0000"/>
              <rect x="100" width="100" height="100" fill="#0000ff"/>
              <circle cx="100" cy="50" r="20" fill="#00ff00"/>
              <g transform="translate(160 50)"><path d="M-10 -10 L10 -10 L10 10 L-10 10 Z" fill="#ffffff"/></g>
            </svg>
            """);

        Assert.Equal((512, 256), (picture.Width, picture.Height));
        Assert.Equal("#FF0000", ColourAt(picture, 100, 128));
        Assert.Equal("#0000FF", ColourAt(picture, 330, 40));
        Assert.Equal("#00FF00", ColourAt(picture, 256, 128));    // the disc covers the join
        Assert.Equal("#FF0000", ColourAt(picture, 196, 128));    // just left of the disc (its edge is at 204.8)
        Assert.Equal("#FFFFFF", ColourAt(picture, 410, 128));    // the square, moved to (160, 50) of the drawing
        Assert.Equal("#0000FF", ColourAt(picture, 450, 128));    // right of the square
    }

    [Fact]
    public void A_drawing_with_no_background_is_clear_where_nothing_is_drawn()
    {
        using var picture = Render("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100"><circle cx="50" cy="50" r="40" fill="#336699"/></svg>""");

        Assert.Equal((512, 512), (picture.Width, picture.Height));
        Assert.Equal("#336699", ColourAt(picture, 256, 256));
        Assert.Equal("clear", ColourAt(picture, 5, 5));
        Assert.Equal("clear", ColourAt(picture, 506, 506));
    }

    [Fact]
    public void A_tall_drawing_is_fitted_by_its_height()
    {
        using var picture = Render("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 50 100"><rect width="50" height="100" fill="#123456"/></svg>""");

        Assert.Equal((256, 512), (picture.Width, picture.Height));
        Assert.Equal("#123456", ColourAt(picture, 128, 500));
    }

    [Fact]
    public void A_drawing_sized_by_width_and_height_with_no_view_box_fills_the_picture()
    {
        using var picture = Render("""<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><rect width="32" height="64" fill="#ff8800"/><rect x="32" width="32" height="64" fill="#0088ff"/></svg>""", target: 128);

        Assert.Equal((128, 128), (picture.Width, picture.Height));
        Assert.Equal("#FF8800", ColourAt(picture, 30, 64));
        Assert.Equal("#0088FF", ColourAt(picture, 98, 64));
    }

    [Fact]
    public void Strokes_opacity_gradients_and_style_sheets_are_drawn()
    {
        // What real logos use: a stroke with no fill, a half-clear shape, a gradient, a class from a style block.
        using var picture = Render("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100">
              <defs>
                <linearGradient id="fade" x1="0" y1="0" x2="1" y2="0">
                  <stop offset="0" stop-color="#000000"/>
                  <stop offset="1" stop-color="#ffffff"/>
                </linearGradient>
                <style>.brand { fill: #cc0066; }</style>
              </defs>
              <rect width="100" height="100" fill="#ffffff"/>
              <rect y="0" width="100" height="20" fill="url(#fade)"/>
              <rect x="10" y="30" width="30" height="30" fill="none" stroke="#008000" stroke-width="6"/>
              <rect x="60" y="30" width="30" height="30" fill="#000000" fill-opacity="0.5"/>
              <rect class="brand" x="10" y="70" width="80" height="20"/>
            </svg>
            """, target: 400);

        Assert.Equal((400, 400), (picture.Width, picture.Height));

        // The gradient runs dark to light along the top band.
        var left = picture.GetPixel(20, 40).Red;
        var middle = picture.GetPixel(200, 40).Red;
        var right = picture.GetPixel(380, 40).Red;
        Assert.True(left < 40 && middle is > 100 and < 160 && right > 215, $"The gradient reads {left}, {middle}, {right} from left to right");

        Assert.Equal("#008000", ColourAt(picture, 40, 180));     // on the stroke (the left side of the outlined square)
        Assert.Equal("#FFFFFF", ColourAt(picture, 100, 180));    // inside the outline: no fill
        var half = picture.GetPixel(300, 180);
        Assert.InRange(half.Red, 120, 136);                      // black at half strength over white
        Assert.Equal("#CC0066", ColourAt(picture, 200, 320));    // the class from the style block
    }

    [Theory]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height="10" fill="none"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height=""")]
    public void A_drawing_with_nothing_to_draw_or_cut_off_comes_back_as_it_was_sent(string svg)
    {
        var bytes = Encoding.UTF8.GetBytes(svg);

        // No picture can be made: the caller gets its own bytes back and shows its placeholder.
        Assert.Same(bytes, ImageDecoder.EnsureRasterBytes(bytes));
    }
}
