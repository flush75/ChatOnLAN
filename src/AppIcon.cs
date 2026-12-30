using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ChatOnLAN;

internal static class AppIcon
{
    private static readonly Dictionary<int, WindowIcon> Icons = new();

    // All icons share the supplied artwork. The tray variant adds the existing unread counter.
    internal static WindowIcon Create(int count = 0)
    {
        count = Math.Clamp(count, 0, 99);
        if (Icons.TryGetValue(count, out var cached)) return cached;
        WindowIcon icon;
        if (count == 0)
        {
            using var stream = AppAssets.OpenIcon();
            icon = new WindowIcon(stream);
        }
        else
        {
            using var stream = AppAssets.OpenIconPng();
            using var source = Bitmap.DecodeToWidth(stream, 64, BitmapInterpolationMode.HighQuality);
            using var canvas = new RenderTargetBitmap(new PixelSize(64, 64));
            using (var context = canvas.CreateDrawingContext())
            {
                context.DrawImage(source, new Rect(0, 0, 64, 64));
                var label = new FormattedText(count.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI", FontStyle.Normal, FontWeight.Bold), 24, Brushes.White);
                double width = Math.Max(30, label.Width + 10);
                var badge = new Rect(64 - width, 0, width, 30);
                context.DrawRectangle(new SolidColorBrush(Color.Parse("#DC4655")), null, badge, 7, 7);
                context.DrawText(label, new Point(badge.X + (badge.Width - label.Width) / 2, (badge.Height - label.Height) / 2));
            }
            icon = new WindowIcon(canvas);
        }
        Icons.Add(count, icon);
        return icon;
    }
}
