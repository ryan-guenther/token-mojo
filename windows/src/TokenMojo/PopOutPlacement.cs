using System.IO;
using System.Text.Json;

namespace TokenMojo;

/// <summary>
/// Remembers where the pop-out was left and its size, as setFrameAutosaveName does on the Mac, and whether it stays on top.
/// </summary>
internal static class PopOutPlacement
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TokenMojo", "popout.json");

    /// <summary>
    /// The position is in physical pixels, so the check below matches the monitors' own coordinates at any scale
    /// factor. The size is in device-independent units, so it means the same on a monitor of any scale.
    /// A size of zero means none was saved (a file written before the pop-out could be resized).
    /// No position means the pop-out was never placed, or was left on a monitor that is gone; it is then centred.
    /// </summary>
    public sealed record Placement(System.Drawing.Point? Position, double Width, double Height, bool OnTop)
    {
        public bool HasSize => Position is not null && Width > 0 && Height > 0;
    }

    public static Placement Load()
    {
        try
        {
            Saved? saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath));
            if (saved is null) return Default;
            if (saved.Left is not int left || saved.Top is not int top) return Default with { OnTop = saved.OnTop };
            System.Drawing.Point position = new(left, top);
            // A monitor may have been unplugged or moved since; the on-top choice stays either way.
            return System.Windows.Forms.Screen.AllScreens.Any(screen => screen.WorkingArea.Contains(position))
                ? new Placement(position, saved.Width, saved.Height, saved.OnTop)
                : Default with { OnTop = saved.OnTop };
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return Default;
        }
    }

    public static void Save(Placement placement)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(
            new Saved(placement.Position?.X, placement.Position?.Y, placement.Width, placement.Height, placement.OnTop)));
    }

    private static readonly Placement Default = new(null, 0, 0, OnTop: true);

    // OnTop defaults to true for a file written before it could be turned off.
    private sealed record Saved(int? Left, int? Top, double Width = 0, double Height = 0, bool OnTop = true);
}
