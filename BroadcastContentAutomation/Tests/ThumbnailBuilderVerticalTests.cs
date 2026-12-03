// Fix #6 (C# side) + start-frame check tests (2026-12-01).
//
// The vertical Reel/Short thumbnail (ThumbnailBuilder.
// BuildVerticalVariantAsync) is the same verified real star photo +
// 1-3 hook words as the landscape variants, composed for the 1080x1920
// cover the Short ships with, with its own 320px mobile legibility
// check scaled for 1080 wide. The start-frame check
// (VerifyVerticalStartFrameAsync, Program.cs) enforces frame 0 = star
// art on the C# --assemble path, the same aHash band (<= 12/64) as the
// Python check_short_start_frame.
//
// The ffmpeg-dependent tests are async Task [Fact]s (the sandbox
// runner awaits a returned Task); the pure legibility checks stay
// synchronous.
using System.Diagnostics;
using System.Reflection;

namespace BroadcastContentAutomation.Tests;

public class ThumbnailBuilderVerticalTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "production", "finish-chunks.py")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new DirectoryNotFoundException("Could not locate repo root (production/finish-chunks.py).");
        }
    }

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-vthumb-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"{file} {args} failed ({proc.ExitCode}): {stderr}");
    }

    private static string RunOutput(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"{file} {args} failed ({proc.ExitCode}): {stderr}");
        return stdout.Trim();
    }

    // A plain 1024x1024 still image, standing in for scene art.
    private static string MakeSquareImage(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        Run("ffmpeg", $"-y -v error -f lavfi -i color=c=0x336699:s=1024x1024 -frames:v 1 \"{path}\"");
        return path;
    }

    // A structured 1080x1920 still (testsrc pattern), standing in for
    // the star art — a solid colour would hash identically to any other
    // solid colour, so the negative start-frame test needs structure.
    private static string MakePatternImage(string dir, string name, string source)
    {
        var path = Path.Combine(dir, name);
        Run("ffmpeg", $"-y -v error -f lavfi -i {source}=size=1080x1920:duration=1 -frames:v 1 \"{path}\"");
        return path;
    }

    private static string MakeVideoFromImage(string imagePath, string outputPath)
    {
        Run("ffmpeg", $"-y -v error -loop 1 -i \"{imagePath}\" -t 1 -pix_fmt yuv420p -r 30 \"{outputPath}\"");
        return outputPath;
    }

    private static (int Width, int Height) ProbeDimensions(string path)
    {
        var output = RunOutput("ffprobe",
            $"-v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0 \"{path}\"");
        var parts = output.Split(',');
        Assert.Equal(2, parts.Length);
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    private static VideoScript ScriptWithArt(string title, params (string? ArtSource, string? Path)[] scenes)
    {
        var script = new VideoScript { Title = title, Description = "Test.", Tags = ["news"] };
        foreach (var (artSource, path) in scenes)
        {
            script.Scenes.Add(new Scene
            {
                Narration = "Test narration for the scene.",
                ArtSource = artSource,
                ImagePath = path,
                LandscapeImagePath = path,
                DurationSeconds = 5,
            });
        }
        return script;
    }

    // --- Vertical mobile legibility ---

    [Fact]
    public void CheckVerticalMobileLegibility_Font60_Passes()
    {
        // 60 * 0.73 * 320/1080 = 12.98px cap height at 320px wide.
        var (height, pass) = ThumbnailBuilder.CheckVerticalMobileLegibility(60);
        Assert.True(height >= 9.0, $"height {height:F2}px");
        Assert.True(pass);
    }

    [Fact]
    public void CheckVerticalMobileLegibility_SmallFont_Fails()
    {
        var (height, pass) = ThumbnailBuilder.CheckVerticalMobileLegibility(30);
        Assert.True(height < 9.0, $"height {height:F2}px");
        Assert.False(pass);
    }

    [Fact]
    public void CheckVerticalMobileLegibility_Uses1080WidthNot1280()
    {
        // The vertical check scales by 320/1080, not the landscape
        // 320/1280 — the same font reads larger on the narrower render.
        var (vertical, _) = ThumbnailBuilder.CheckVerticalMobileLegibility(60);
        var (landscape, _) = ThumbnailBuilder.CheckMobileLegibility(60);
        Assert.True(vertical > landscape, $"vertical {vertical:F2} should exceed landscape {landscape:F2}");
    }

    // --- Vertical variant build ---

    [Fact]
    public async Task BuildVerticalVariant_SquareCommonsArt_Is1080x1920WithWords()
    {
        var dir = TempDir("square");
        var art = MakeSquareImage(dir, "scene01-art.png");
        var script = ScriptWithArt("Cristiano Ronaldo Scores His 900th Career Goal",
            ("wikimedia-commons", art));
        var outPath = Path.Combine(dir, "test-en-short.thumb.jpg");

        var variant = await ThumbnailBuilder.BuildVerticalVariantAsync(
            new GenConfig(), script, legacyBase: art, outputPath: outPath);

        Assert.Equal(outPath, variant.Path);
        Assert.True(File.Exists(outPath), "vertical thumbnail not written");
        Assert.Equal((1080, 1920), ProbeDimensions(outPath));
        Assert.Equal("CAREER GOAL", variant.Words);
        Assert.True(variant.MobileCheckPass, $"mobile check failed at font {variant.FontSizePx}");
        Assert.True(File.Exists(variant.PreviewPath), "mobile preview not written");
        Assert.Equal((320, 568), ProbeDimensions(variant.PreviewPath));
    }

    [Fact]
    public async Task BuildVerticalVariant_NonRankedStar_FallsBackToLegacyBase()
    {
        var dir = TempDir("fallback");
        var art = MakeSquareImage(dir, "scene01-art.png");
        var script = ScriptWithArt("Local Band Releases Surprise Album",
            ("cloudflare-flux", art));
        var outPath = Path.Combine(dir, "test-en-short.thumb.jpg");

        var variant = await ThumbnailBuilder.BuildVerticalVariantAsync(
            new GenConfig(), script, legacyBase: art, outputPath: outPath);

        Assert.True(File.Exists(outPath), "vertical thumbnail not written");
        Assert.Equal((1080, 1920), ProbeDimensions(outPath));
    }

    [Fact]
    public async Task BuildVerticalVariant_MissingBase_Throws()
    {
        var dir = TempDir("missing");
        var script = ScriptWithArt("Cristiano Ronaldo Scores His 900th Career Goal");
        var missing = Path.Combine(dir, "no-such-art.png");
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await ThumbnailBuilder.BuildVerticalVariantAsync(
                new GenConfig(), script, legacyBase: missing,
                outputPath: Path.Combine(dir, "test-en-short.thumb.jpg")));
    }

    // --- Start-frame check (Program.cs, via reflection) ---

    private static async Task VerifyStartFrameAsync(GenConfig cfg, string verticalPath, string workDir)
    {
        try
        {
            var task = ReflectionHelper.Invoke<Task>(ReflectionHelper.VideoGen,
                "VerifyVerticalStartFrameAsync", cfg, verticalPath, workDir);
            await task;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // Reflection wraps the helper's throw; rethrow the real one
            // so Assert.Throws sees the InvalidOperationException.
            throw ex.InnerException;
        }
    }

    [Fact]
    public async Task StartFrameCheck_Frame0IsStarArt_Passes()
    {
        var dir = TempDir("pass");
        var starArt = MakePatternImage(dir, "scene00-art.png", "testsrc");
        var video = MakeVideoFromImage(starArt, Path.Combine(dir, "test-en-short.mp4"));
        await VerifyStartFrameAsync(new GenConfig(), video, dir);
        Assert.False(File.Exists(Path.Combine(dir, "start-frame-check.jpg")),
            "temp frame grab must be removed");
    }

    [Fact]
    public async Task StartFrameCheck_Frame0IsDifferentImage_Fails()
    {
        var dir = TempDir("fail");
        MakePatternImage(dir, "scene00-art.png", "testsrc");
        var otherArt = MakePatternImage(dir, "other.png", "testsrc2");
        var video = MakeVideoFromImage(otherArt, Path.Combine(dir, "test-en-short.mp4"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await VerifyStartFrameAsync(new GenConfig(), video, dir));
        Assert.Contains("NOT the star art", ex.Message);
    }

    [Fact]
    public async Task StartFrameCheck_MissingStarArt_Fails()
    {
        var dir = TempDir("missing");
        var otherArt = MakePatternImage(dir, "other.png", "testsrc");
        var video = MakeVideoFromImage(otherArt, Path.Combine(dir, "test-en-short.mp4"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await VerifyStartFrameAsync(new GenConfig(), video, dir));
        Assert.Contains("scene00-art.png is missing", ex.Message);
    }
}
