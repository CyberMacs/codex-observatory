using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace OpenAIWorkTank.Tray;

public static class DynamicTrayIconRenderer
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool DestroyIcon(IntPtr handle);
    public static Icon Create(int? weekly, string state, bool stale)
    {
        using var bitmap = new Bitmap(64, 64);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var background = new SolidBrush(Color.FromArgb(stale ? 160 : 250, 12, 28, 45));
        g.FillRoundedRectangle(background, new Rectangle(0, 0, 64, 64), 10);
        var value = state switch { "auth" => "!", "missing" => "×", _ => weekly?.ToString() ?? "–" };
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = StringAlignment.Center;
        format.LineAlignment = StringAlignment.Center;
        using var font = new Font("Segoe UI", value.Length switch { 3 => 33, 2 => 47, _ => 51 }, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(weekly is null ? Color.White : Color.FromArgb(111, 240, 220));
        g.DrawString(value, font, brush, new RectangleF(0, 0, 64, 64), format);
        var handle = bitmap.GetHicon(); try { using var icon = Icon.FromHandle(handle); return (Icon)icon.Clone(); } finally { DestroyIcon(handle); }
    }
    private static void FillRoundedRectangle(this Graphics g, Brush brush, Rectangle rect, int radius)
    {
        using var path = new GraphicsPath(); path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90); path.AddArc(rect.Right - radius, rect.Top, radius, radius, 270, 90); path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90); path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90); path.CloseFigure(); g.FillPath(brush, path);
    }
}
