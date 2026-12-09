using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenTranslator.Services;

internal static class GifKeyOverlayRenderer
{
  internal static BitmapSource Render(BitmapSource frame, string? text)
  {
    if (string.IsNullOrWhiteSpace(text) || frame.PixelWidth < 40 || frame.PixelHeight < 24)
    {
      return frame;
    }

    var source = frame.Format == PixelFormats.Bgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
    var bounds = new Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight);
    using var bitmap = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    var bits = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, bitmap.PixelFormat);
    try
    {
      source.CopyPixels(System.Windows.Int32Rect.Empty, bits.Scan0, bits.Stride * bits.Height, bits.Stride);
    }
    finally
    {
      bitmap.UnlockBits(bits);
    }

    using (var graphics = Graphics.FromImage(bitmap))
    {
      var scale = Math.Clamp(Math.Min(bounds.Width / 480f, bounds.Height / 270f), 0.45f, 1.5f);
      using var font = new Font("Segoe UI", 18 * scale, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
      using var format = new StringFormat
      {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        Trimming = StringTrimming.EllipsisCharacter,
        FormatFlags = StringFormatFlags.NoWrap,
      };
      var textSize = graphics.MeasureString(text, font);
      var margin = 12 * scale;
      var width = Math.Min(bounds.Width - 2 * margin, textSize.Width + 26 * scale);
      var height = Math.Min(bounds.Height - 2 * margin, textSize.Height + 14 * scale);
      var badge = new RectangleF((bounds.Width - width) / 2, bounds.Height - margin - height, width, height);
      var radius = Math.Min(8 * scale, Math.Min(width, height) / 2);
      using var path = new GraphicsPath();
      path.AddArc(badge.Left, badge.Top, radius * 2, radius * 2, 180, 90);
      path.AddArc(badge.Right - radius * 2, badge.Top, radius * 2, radius * 2, 270, 90);
      path.AddArc(badge.Right - radius * 2, badge.Bottom - radius * 2, radius * 2, radius * 2, 0, 90);
      path.AddArc(badge.Left, badge.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
      path.CloseFigure();
      graphics.SmoothingMode = SmoothingMode.AntiAlias;
      graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
      using var background = new SolidBrush(System.Drawing.Color.FromArgb(225, 25, 28, 35));
      graphics.FillPath(background, path);
      graphics.DrawString(text, font, System.Drawing.Brushes.White, badge, format);
    }

    bits = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, bitmap.PixelFormat);
    try
    {
      var result = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgra32, null, bits.Scan0, bits.Stride * bits.Height, bits.Stride);
      result.Freeze();
      return result;
    }
    finally
    {
      bitmap.UnlockBits(bits);
    }
  }
}
