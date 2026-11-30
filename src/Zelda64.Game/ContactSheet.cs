using SkiaSharp;

namespace Zelda64.Game;

/// <summary>
/// Thumbnail strip for test runs: every Nth frame is scaled down, stamped with its field number and packed into
/// sheets of 8 x 6, so a whole run can be reviewed without thousands of full-size screenshots.
/// </summary>
public sealed class ContactSheet : IDisposable
{
    private const int Cols = 8, Rows = 6, ThumbW = 240, ThumbH = 180;
    private readonly string _dir, _prefix;
    private SKBitmap? _sheet;
    private SKCanvas? _canvas;
    private int _count;
    private long _firstField;
    private readonly SKPaint _text = new() { Color = SKColors.Yellow, IsAntialias = true };
    private readonly SKFont _font = new(SKTypeface.Default, 16);
    private readonly SKPaint _shadow = new() { Color = new SKColor(0, 0, 0, 200) };

    public int SheetsWritten { get; private set; }

    public ContactSheet(string dir, string prefix)
    {
        _dir = dir;
        _prefix = prefix;
        Directory.CreateDirectory(dir);
    }

    public void Add(SKBitmap frame, long field, string? note = null)
    {
        if (_sheet == null)
        {
            _sheet = new SKBitmap(Cols * ThumbW, Rows * ThumbH, SKColorType.Bgra8888, SKAlphaType.Opaque);
            _canvas = new SKCanvas(_sheet);
            _canvas.Clear(SKColors.Black);
            _firstField = field;
        }
        int x = (_count % Cols) * ThumbW, y = (_count / Cols) * ThumbH;
        // Keep the 4:3 game area: crop pillarbox bars of wide windows.
        float srcW = Math.Min(frame.Width, frame.Height * 4f / 3f);
        var src = new SKRect((frame.Width - srcW) / 2, 0, (frame.Width + srcW) / 2, frame.Height);
        using (var img = SKImage.FromBitmap(frame))
            _canvas!.DrawImage(img, src, new SKRect(x, y, x + ThumbW, y + ThumbH), new SKSamplingOptions(SKFilterMode.Linear));
        string label = note == null ? $"{field}" : $"{field} {note}";
        _canvas!.DrawRect(x, y, 8 + label.Length * 9, 20, _shadow);
        _canvas.DrawText(label, x + 4, y + 15, _font, _text);
        if (++_count == Cols * Rows) Flush();
    }

    public void Flush()
    {
        if (_sheet == null || _count == 0) return;
        string path = Path.Combine(_dir, $"{_prefix}-sheet-{_firstField:D6}.png");
        using (var data = _sheet.Encode(SKEncodedImageFormat.Png, 90))
        using (var fs = File.Create(path)) data.SaveTo(fs);
        _canvas!.Dispose(); _sheet.Dispose();
        _canvas = null; _sheet = null; _count = 0;
        SheetsWritten++;
    }

    public void Dispose()
    {
        Flush();
        _text.Dispose(); _font.Dispose(); _shadow.Dispose();
    }
}
