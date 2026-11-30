using SkiaSharp;
using Zelda64.Platform;

namespace Zelda64.Launcher;

/// <summary>A controller-friendly file picker (drives, folders, files with given extensions).</summary>
public sealed class FileBrowserPage : MenuPage
{
    private readonly string[] _extensions;
    private readonly Action<string> _onPick;
    private string? _dir;
    private readonly string _what;

    public static string? LastDirectory;

    public FileBrowserPage(string what, string[] extensions, Action<string> onPick, string? startDir = null)
    {
        _what = what;
        _extensions = extensions;
        _onPick = onPick;
        _dir = startDir != null && Directory.Exists(startDir) ? startDir : LastDirectory;
        OnBack = Up;
        Alt1Label = "Up a folder";
        OnAlt1 = Up;
        Refresh();
    }

    private void Up()
    {
        if (_dir == null) { App.Pop(); return; }
        _dir = Path.GetDirectoryName(_dir.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } parent && parent != _dir ? parent : null;
        Refresh();
    }

    private void Refresh()
    {
        Title = $"Choose {_what}";
        Header = () => (_dir ?? "This computer") + $"   ({string.Join(", ", _extensions)})";
        Items = [];
        Selected = 0;
        Scroll = 0;
        if (_dir == null)
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
            {
                string root = d.RootDirectory.FullName;
                string label = string.IsNullOrEmpty(d.VolumeLabel) ? root : $"{root}  {d.VolumeLabel}";
                Items.Add(new MenuItem { Label = label, Color = () => Theme.Accent, Confirm = () => { _dir = root; Refresh(); } });
            }
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Items.Add(new MenuItem { Label = "Home folder", Detail = () => home, Confirm = () => { _dir = home; Refresh(); } });
            return;
        }
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(_dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('$') || name.StartsWith('.')) continue;
                string path = sub;
                Items.Add(new MenuItem { Label = name + Path.DirectorySeparatorChar, Color = () => Theme.Accent, Confirm = () => { _dir = path; Refresh(); } });
            }
            foreach (var file in Directory.EnumerateFiles(_dir).Where(f => _extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                         .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string path = file;
                long size = new FileInfo(file).Length;
                Items.Add(new MenuItem
                {
                    Label = Path.GetFileName(file), Detail = () => $"{size / 1048576.0:0.0} MB",
                    Confirm = () => { LastDirectory = _dir; App.Pop(); _onPick(path); },
                });
            }
        }
        catch (Exception e)
        {
            Items.Add(new MenuItem { Label = $"Can't open this folder: {e.Message}", Color = () => Theme.Bad, Confirm = Up });
        }
    }

    public override (GlyphButton, string)[] Prompts => [(GlyphButton.West, "Up a folder"), (GlyphButton.South, "Open"), (GlyphButton.East, "Back")];
}
