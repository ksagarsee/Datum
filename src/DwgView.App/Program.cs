using Avalonia;
using DwgView.Core;
using SkiaSharp;

namespace DwgView.App;

/// <summary>
/// Desktop entry. A drawing path opens the window.
/// <c>--snapshot drawing.dwg out.png fit</c> writes a 1400 by 900 PNG and returns. Use <c>page:Name</c> instead of <c>fit</c> for one layout.
/// </summary>
sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--snapshot")
        {
            WriteSnapshot(args[1], args[2], args.Length > 3 ? args[3] : "fit");
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    static void WriteSnapshot(string input, string output, string frame)
    {
        var logPath = output + ".log";
        try
        {
            var scene = DwgScene.Load(input);
            var pageIndex = 0;
            Bounds bounds;
            if (frame.StartsWith("page:", StringComparison.OrdinalIgnoreCase))
            {
                var name = frame[5..];
                pageIndex = Array.FindIndex(scene.Pages, page => page.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (pageIndex < 0)
                {
                    throw new ArgumentException("Unknown page " + name);
                }

                var page = scene.Pages[pageIndex];
                bounds = page.IsModel ? scene.MainBounds : page.Fit;
            }
            else
            {
                bounds = frame == "fit" ? scene.MainBounds : ParseBounds(frame);
            }

            const int width = 1400;
            const int height = 900;
            var zoom = 0.92f * MathF.Min(width / Math.Max(bounds.Width, 1e-6f), height / Math.Max(bounds.Height, 1e-6f));
            var started = System.Diagnostics.Stopwatch.StartNew();
            using var world = WorldDraw.Create(scene, scene.Layers.Select(layer => layer.Visible).ToArray());
            var built = started.Elapsed.TotalMilliseconds;
            using var bitmap = world.Render(width, height, bounds.CenterX, bounds.CenterY, zoom, pageIndex);
            var rendered = started.Elapsed.TotalMilliseconds;
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("PNG encode failed.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            using (var stream = File.Create(output))
            {
                data.SaveTo(stream);
            }

            var note = scene.Labels.FirstOrDefault(label => label.Text.Contains("SPLIT TOP 304", StringComparison.Ordinal));
            var lines = new[]
            {
                $"segments={scene.Segments.Length} labels={scene.Labels.Length} patches={scene.Patches.Length} skipped={scene.Skipped}",
                $"pages={scene.Pages.Length} page={(pageIndex < scene.Pages.Length ? scene.Pages[pageIndex].Name : "Model")} views={(pageIndex < scene.Pages.Length ? scene.Pages[pageIndex].Views.Length : 0)} paperSegs={(pageIndex < scene.Pages.Length ? scene.Pages[pageIndex].Segments.Length : 0)}",
                $"build={built:0}ms render={rendered - built:0}ms",
                $"bounds={bounds.MinX:0.###},{bounds.MinY:0.###} {bounds.MaxX:0.###},{bounds.MaxY:0.###} zoom={zoom:0.###}",
                note.Text is null
                    ? "note=missing"
                    : $"note={note.Text} at {note.X:0.###},{note.Y:0.###} h={note.Height:0.###}",
                $"wrote {output}"
            };
            File.WriteAllLines(logPath, lines);
            foreach (var line in lines)
            {
                Console.WriteLine(line);
            }
        }
        catch (Exception ex)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
            File.WriteAllText(logPath, ex.ToString());
            Console.Error.WriteLine(ex);
            Environment.ExitCode = 1;
        }
    }

    static Bounds ParseBounds(string frame)
    {
        var parts = frame.Split(',');
        if (parts.Length != 4 || !parts.All(part => float.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)))
        {
            throw new ArgumentException("Frame must be fit, page:Name, or minx,miny,maxx,maxy");
        }

        var n = parts.Select(part => float.Parse(part, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return new Bounds(n[0], n[1], n[2], n[3]);
    }
}
