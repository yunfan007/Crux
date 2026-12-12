using System.Diagnostics;
using System.Text;

namespace Crux.Core;

/// <summary>
/// 差分刷屏器：只重写与上一帧不同的行，既避免闪烁也压住长历史下的刷新开销。
/// </summary>
public sealed class ConsoleRenderer
{
    private string[] _previous = Array.Empty<string>();
    private readonly StringBuilder _sb = new(1 << 16);
    private int _width;
    private int _height;

    public int Frames { get; private set; }
    public double LastFlushMs { get; private set; }

    /// <summary>整帧输出；尺寸变化时自动全量重绘。</summary>
    public void Flush(Canvas canvas, Painter painter, bool force = false)
    {
        var sw = Stopwatch.StartNew();
        var rows = canvas.Serialize(painter);
        bool sizeChanged = canvas.W != _width || canvas.H != _height || _previous.Length != rows.Length;

        _sb.Clear();
        if (sizeChanged || force) _sb.Append("\u001b[2J");

        for (int y = 0; y < rows.Length; y++)
        {
            if (!force && !sizeChanged && y < _previous.Length && _previous[y] == rows[y]) continue;
            _sb.Append("\u001b[").Append(y + 1).Append(";1H");
            _sb.Append(rows[y]);
        }

        if (_sb.Length > 0)
        {
            Console.Out.Write(_sb.ToString());
            Console.Out.Flush();
        }

        _previous = rows;
        _width = canvas.W;
        _height = canvas.H;
        Frames++;
        LastFlushMs = sw.Elapsed.TotalMilliseconds;
    }

    public void Invalidate()
    {
        _previous = Array.Empty<string>();
    }
}
