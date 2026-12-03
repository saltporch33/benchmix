using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Xunit;

namespace Benchmix.Mobile.Tests;

public class ViewportTests
{
    static Viewport View(double length = 240) => new() { WidthPixels = 1000, LeftPadPixels = 20, LengthSeconds = length };

    [Fact]
    public void Fit_shows_the_whole_song_with_0_00_just_inside_the_left_edge()
    {
        var v = View();
        v.Fit();
        Assert.Equal(20, v.XOf(0), 6);
        Assert.InRange(v.XOf(240), 900, 980);
        Assert.Equal(v.MinPixelsPerSecond, v.PixelsPerSecond);
    }

    [Fact]
    public void A_zoom_keeps_the_moment_under_the_fingers_where_it_is()
    {
        var v = View();
        v.Restore(50, 30);
        double under = v.SecondsAt(640);
        v.ZoomAbout(640, 3);
        Assert.Equal(150, v.PixelsPerSecond, 9);
        Assert.Equal(under, v.SecondsAt(640), 9);
    }

    [Fact]
    public void It_cannot_zoom_out_past_the_whole_song_or_in_past_the_limit()
    {
        var v = View();
        v.Restore(50, 0);
        v.ZoomAbout(500, 0.0001);
        Assert.Equal(v.MinPixelsPerSecond, v.PixelsPerSecond);
        v.ZoomAbout(500, 1e9);
        Assert.Equal(Viewport.MaxPixelsPerSecond, v.PixelsPerSecond);
        v.ZoomAbout(500, double.NaN);                            // a pinch of no width must not poison the zoom
        v.ZoomAbout(500, 0);
        Assert.Equal(Viewport.MaxPixelsPerSecond, v.PixelsPerSecond);
    }

    [Fact]
    public void A_scroll_stops_at_the_start_and_leaves_some_of_the_song_on_screen_at_the_end()
    {
        var v = View();
        v.Restore(100, 10);
        v.ScrollByPixels(1_000_000);                             // dragged far to the right: back to the start
        Assert.Equal(20, v.XOf(0), 6);
        Assert.True(v.AtLeftEnd);

        v.ScrollByPixels(-10_000_000);
        Assert.True(v.AtRightEnd);
        Assert.Equal(200, v.XOf(240), 6);                        // the end of the song a fifth of the way across
    }
}

public class WaveColumnsTests
{
    /// <summary>A clip whose every sample is its own frame number, scaled: a column's lowest and highest say exactly which frames it drew.</summary>
    static AudioClip Positional(int frames)
    {
        var x = new float[frames * 2];
        for (int f = 0; f < frames; f++) x[f * 2] = x[f * 2 + 1] = f / (float)frames;
        return AudioClip.FromSamples("positional", x, 48000);
    }

    [Fact]
    public void Zoomed_in_each_column_draws_exactly_its_own_frames_from_the_samples()
    {
        const int frames = 48000;
        var clip = Positional(frames);
        var min = new float[10];
        var max = new float[10];
        // 100 frames a pixel, starting 1000 frames into the file, from the clip's 5th column.
        int filled = WaveColumns.Compute(clip, sourceStartFrame: 1000, lengthFrames: 20000, framesPerPixel: 100, firstColumn: 5, min, max);
        Assert.Equal(10, filled);
        for (int k = 0; k < 10; k++)
        {
            Assert.Equal((1000 + (5 + k) * 100) / (float)frames, min[k]);
            Assert.Equal((1000 + (5 + k + 1) * 100 - 1) / (float)frames, max[k]);
        }
    }

    [Fact]
    public void Zoomed_out_a_column_is_drawn_from_the_peak_envelope_and_covers_its_frames()
    {
        const int frames = 480000;
        var clip = Positional(frames);
        var min = new float[4];
        var max = new float[4];
        int filled = WaveColumns.Compute(clip, 0, frames, framesPerPixel: 4096, firstColumn: 10, min, max);
        Assert.Equal(4, filled);
        for (int k = 0; k < 4; k++)
        {
            // Whole 512-frame buckets: the column's highest frame is inside what it shows, and it reaches no
            // further than a bucket past it. The envelope always takes in zero, as the desktop's does, so on
            // this all-positive clip the low side reads 0.
            float highest = ((10 + k + 1) * 4096 - 1) / (float)frames;
            Assert.InRange(max[k], highest, highest + 512f / frames);
            Assert.Equal(0f, min[k]);
        }
    }

    [Fact]
    public void It_stops_where_the_clip_ends_and_closer_in_than_a_frame_a_pixel_shows_the_one_frame_under_it()
    {
        var clip = Positional(48000);
        var min = new float[50];
        var max = new float[50];
        Assert.Equal(20, WaveColumns.Compute(clip, 0, lengthFrames: 2000, framesPerPixel: 100, firstColumn: 0, min, max));
        Assert.Equal(0, WaveColumns.Compute(clip, 0, lengthFrames: 2000, framesPerPixel: 100, firstColumn: 20, min, max));

        // A quarter of a frame per pixel: four columns show frame 7, the next four frame 8.
        Assert.Equal(8, WaveColumns.Compute(clip, 0, 48000, framesPerPixel: 0.25, firstColumn: 28, min.AsSpan(0, 8), max.AsSpan(0, 8)));
        for (int k = 0; k < 4; k++) Assert.Equal(7 / 48000f, min[k]);
        for (int k = 4; k < 8; k++) Assert.Equal(8 / 48000f, max[k]);
    }
}

public class ProjectLibraryTests : IDisposable
{
    private readonly Scratch _s = new();
    public void Dispose() => _s.Dispose();

    [Fact]
    public void A_new_project_gets_a_folder_of_its_own_with_room_for_the_songs_copy()
    {
        var library = new ProjectLibrary(Path.Combine(_s.Folder, "projects"));
        var now = new DateTime(2026, 12, 2, 21, 30, 0);
        var first = library.Create("My Song (Clean).MP3", now);
        var second = library.Create("My Song (Clean).MP3", now);

        Assert.NotEqual(first.Folder, second.Folder);
        Assert.True(Directory.Exists(Path.GetDirectoryName(first.SongFile)));
        Assert.EndsWith("My Song (Clean).mp3", first.SongFile);
        Assert.EndsWith("My Song (Clean).benchmix", first.ProjectFile);
        Assert.Empty(library.List());                            // a folder with no project in it yet is not a project
    }

    [Fact]
    public async Task Projects_are_listed_newest_first_and_a_deleted_one_is_gone_with_its_song()
    {
        var library = new ProjectLibrary(Path.Combine(_s.Folder, "projects"));
        var a = library.Create("first.wav", new DateTime(2026, 12, 1, 10, 0, 0));
        File.Copy(_s.Ramp(), a.SongFile);
        using (await PhoneEditor.CreateAsync(a.ProjectFile, a.SongFile, null, 44100)) { }
        File.SetLastWriteTime(a.ProjectFile, new DateTime(2026, 12, 1, 10, 0, 0));

        var b = library.Create("second.wav", new DateTime(2026, 12, 2, 10, 0, 0));
        File.Copy(_s.Ramp(), b.SongFile);
        using (await PhoneEditor.CreateAsync(b.ProjectFile, b.SongFile, null, 44100)) { }

        var list = library.List();
        Assert.Equal(new[] { "second", "first" }, list.Select(e => e.Name));
        Assert.True(list[0].Bytes > new FileInfo(b.SongFile).Length, "The size shown leaves out the song's copy, which is nearly all of it.");

        Assert.True(library.Delete(list[1]));
        Assert.False(Directory.Exists(a.Folder));
        Assert.Equal("second", Assert.Single(library.List()).Name);
        Assert.True(File.Exists(_s.Ramp()));                     // the file it was copied from is not the library's to touch
    }

    [Fact]
    public void A_songs_name_is_made_safe_for_a_folder()
    {
        Assert.Equal("AC_DC - T.N.T", ProjectLibrary.Safe("AC/DC - T.N.T."));
        Assert.Equal("Song", ProjectLibrary.Safe("   "));
        Assert.Equal("a_b_c", ProjectLibrary.Safe("a:b?c"));
        Assert.Equal(60, ProjectLibrary.Safe(new string('x', 200)).Length);
    }

    [Fact]
    public void Delete_never_reaches_outside_the_library()
    {
        var library = new ProjectLibrary(Path.Combine(_s.Folder, "projects"));
        string outside = Path.Combine(_s.Folder, "elsewhere");
        Directory.CreateDirectory(outside);
        var entry = new ProjectLibrary.Entry(outside, Path.Combine(outside, "x.benchmix"), "x", DateTime.Now, 0);
        Assert.False(library.Delete(entry));
        Assert.True(Directory.Exists(outside));
    }
}
