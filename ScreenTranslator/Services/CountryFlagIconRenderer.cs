using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using ScreenTranslator.Interop;

namespace ScreenTranslator.Services;

public static class CountryFlagIconRenderer
{
  private const int DesignSize = 32;
  private static readonly Rectangle FlagRect = new(0, 2, 32, 26);

  public static int GetSystemTrayIconSize()
  {
    try
    {
      var sm = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
      if (sm >= 16 && sm <= 64)
        return sm;
    }
    catch
    {
      // Fallback to 32px.
    }

    return DesignSize;
  }

  public static Icon Render(ProxyStatusSnapshot snapshot, int size = 0)
  {
    var targetSize = size > 0 ? Math.Clamp(size, 16, 64) : GetSystemTrayIconSize();
    using var bmp = RenderBitmap(snapshot, targetSize);
    var hIcon = bmp.GetHicon();
    try
    {
      using var temp = Icon.FromHandle(hIcon);
      return (Icon)temp.Clone();
    }
    finally
    {
      NativeMethods.DestroyIcon(hIcon);
    }
  }

  internal static Bitmap RenderBitmap(ProxyStatusSnapshot snapshot, int size = DesignSize)
  {
    var targetSize = Math.Clamp(size, 16, 64);
    var bmp = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    g.Clear(Color.Transparent);

    if (targetSize != DesignSize)
    {
      var scale = targetSize / (float)DesignSize;
      g.ScaleTransform(scale, scale);
    }

    switch (snapshot.Kind)
    {
      case ProxyStatusKind.Checking:
        DrawCheckingIcon(g);
        return bmp;

      case ProxyStatusKind.Error when string.IsNullOrWhiteSpace(snapshot.CountryCode):
        DrawErrorIcon(g);
        return bmp;
    }

    if (string.IsNullOrWhiteSpace(snapshot.CountryCode))
    {
      DrawGlobeBadge(g);
    }
    else
    {
      DrawFlag(g, snapshot.CountryCode.Trim().ToUpperInvariant(), FlagRect);
      if (snapshot.Kind == ProxyStatusKind.Error)
      {
        using var dimBrush = new SolidBrush(Color.FromArgb(95, 17, 24, 39));
        g.FillRectangle(dimBrush, FlagRect);
      }

      using var borderPen = new Pen(Color.FromArgb(55, 0, 0, 0), 1f);
      g.DrawRectangle(borderPen, FlagRect.X, FlagRect.Y, FlagRect.Width - 1, FlagRect.Height - 1);
    }

    DrawStatusBadge(g, snapshot.Kind);
    return bmp;
  }

  private static void DrawCheckingIcon(Graphics g)
  {
    using var bgBrush = new SolidBrush(Color.FromArgb(59, 130, 246));
    g.FillEllipse(bgBrush, 1, 1, 30, 30);

    using var dotBrush = new SolidBrush(Color.White);
    g.FillEllipse(dotBrush, 7.2f, 13.5f, 4.4f, 4.4f);
    g.FillEllipse(dotBrush, 13.8f, 13.5f, 4.4f, 4.4f);
    g.FillEllipse(dotBrush, 20.4f, 13.5f, 4.4f, 4.4f);
  }

  private static void DrawErrorIcon(Graphics g)
  {
    using var bgBrush = new SolidBrush(Color.FromArgb(244, 42, 42));
    g.FillEllipse(bgBrush, 1, 1, 30, 30);

    using var whiteBrush = new SolidBrush(Color.White);
    g.FillRectangle(whiteBrush, 13.8f, 6.2f, 4.4f, 12.2f);
    g.FillEllipse(whiteBrush, 13.6f, 21.0f, 4.8f, 4.8f);
  }

  private static void DrawGlobeBadge(Graphics g)
  {
    using var bgBrush = new SolidBrush(Color.FromArgb(37, 125, 255));
    g.FillEllipse(bgBrush, 1, 1, 29, 29);

    using var linePen = new Pen(Color.White, 1.8f);
    g.DrawEllipse(linePen, 2f, 2f, 27f, 27f);
    g.DrawEllipse(linePen, 9f, 2f, 13f, 27f);
    g.DrawLine(linePen, 2.5f, 15.5f, 28.5f, 15.5f);
  }

  private static void DrawStatusBadge(Graphics g, ProxyStatusKind kind)
  {
    var badgeRect = kind == ProxyStatusKind.Error
      ? new RectangleF(19f, 19f, 12f, 12f)
      : new RectangleF(21.5f, 21.5f, 9.5f, 9.5f);

    var fillColor = kind switch
    {
      ProxyStatusKind.Healthy => Color.FromArgb(34, 230, 96),
      ProxyStatusKind.Warning => Color.FromArgb(255, 174, 0),
      ProxyStatusKind.Error => Color.FromArgb(255, 45, 45),
      _ => Color.FromArgb(148, 163, 184),
    };

    using var outerBrush = new SolidBrush(Color.FromArgb(235, 15, 23, 42));
    g.FillEllipse(outerBrush, badgeRect.X - 1.4f, badgeRect.Y - 1.4f, badgeRect.Width + 2.8f, badgeRect.Height + 2.8f);

    using var innerBrush = new SolidBrush(fillColor);
    g.FillEllipse(innerBrush, badgeRect);

    if (kind == ProxyStatusKind.Error)
    {
      using var whiteBrush = new SolidBrush(Color.White);
      g.FillRectangle(whiteBrush, badgeRect.X + 4.9f, badgeRect.Y + 2.1f, 2.2f, 4.9f);
      g.FillEllipse(whiteBrush, badgeRect.X + 4.8f, badgeRect.Y + 8.0f, 2.4f, 2.4f);
    }
  }

  private static void DrawFlag(Graphics g, string code, Rectangle r)
  {
    var prevClip = g.Clip;
    g.SetClip(r);
    try
    {
      switch (code)
      {
        case "JP":
          FillRect(g, r, Color.White);
          FillCircle(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, 7.6f, Color.FromArgb(242, 24, 54));
          break;

        case "US":
          DrawUnitedStates(g, r);
          break;

        case "CN":
          DrawChina(g, r);
          break;

        case "HK":
          DrawHongKong(g, r);
          break;

        case "TW":
          DrawTaiwan(g, r);
          break;

        case "SG":
          DrawSingapore(g, r);
          break;

        case "KR":
          DrawSouthKorea(g, r);
          break;

        case "GB":
          DrawUnitedKingdom(g, r);
          break;

        case "DE":
          DrawHorizontalTriband(g, r, Color.FromArgb(24, 24, 27), Color.FromArgb(245, 32, 32), Color.FromArgb(255, 218, 0));
          break;

        case "FR":
          DrawVerticalTriband(g, r, Color.FromArgb(14, 98, 226), Color.White, Color.FromArgb(255, 42, 42));
          break;

        case "NL":
          DrawHorizontalTriband(g, r, Color.FromArgb(238, 34, 48), Color.White, Color.FromArgb(24, 92, 214));
          break;

        case "LU":
          DrawHorizontalTriband(g, r, Color.FromArgb(255, 48, 64), Color.White, Color.FromArgb(0, 184, 245));
          break;

        case "RU":
          DrawHorizontalTriband(g, r, Color.White, Color.FromArgb(16, 98, 238), Color.FromArgb(245, 36, 36));
          break;

        case "IT":
          DrawVerticalTriband(g, r, Color.FromArgb(0, 184, 86), Color.White, Color.FromArgb(245, 36, 48));
          break;

        case "IE":
          DrawVerticalTriband(g, r, Color.FromArgb(16, 185, 108), Color.White, Color.FromArgb(255, 146, 42));
          break;

        case "BE":
          DrawVerticalTriband(g, r, Color.FromArgb(24, 24, 27), Color.FromArgb(255, 224, 20), Color.FromArgb(255, 42, 56));
          break;

        case "RO":
          DrawVerticalTriband(g, r, Color.FromArgb(18, 86, 226), Color.FromArgb(255, 220, 16), Color.FromArgb(245, 34, 48));
          break;

        case "ES":
          DrawHorizontalBands(g, r,
            (0.25f, Color.FromArgb(235, 28, 38)),
            (0.50f, Color.FromArgb(255, 212, 0)),
            (0.25f, Color.FromArgb(235, 28, 38)));
          FillRect(g, new RectangleF(r.X + 7.2f, r.Y + 9.0f, 4.8f, 7.6f), Color.FromArgb(220, 28, 38));
          break;

        case "AT":
          DrawHorizontalTriband(g, r, Color.FromArgb(252, 42, 58), Color.White, Color.FromArgb(252, 42, 58));
          break;

        case "HU":
          DrawHorizontalTriband(g, r, Color.FromArgb(238, 42, 62), Color.White, Color.FromArgb(42, 164, 88));
          break;

        case "BG":
          DrawHorizontalTriband(g, r, Color.White, Color.FromArgb(0, 184, 124), Color.FromArgb(245, 42, 28));
          break;

        case "PL":
          DrawHorizontalBiband(g, r, Color.White, Color.FromArgb(250, 28, 68));
          break;

        case "ID":
          DrawHorizontalBiband(g, r, Color.FromArgb(245, 28, 44), Color.White);
          break;

        case "UA":
          DrawHorizontalBiband(g, r, Color.FromArgb(18, 126, 255), Color.FromArgb(255, 224, 0));
          break;

        case "CH":
          FillRect(g, r, Color.FromArgb(245, 34, 34));
          FillRect(g, new RectangleF(r.X + r.Width / 2f - 2.8f, r.Y + 5.0f, 5.6f, 16f), Color.White);
          FillRect(g, new RectangleF(r.X + r.Width / 2f - 8.0f, r.Y + r.Height / 2f - 2.8f, 16f, 5.6f), Color.White);
          break;

        case "SE":
          DrawNordicCross(g, r, Color.FromArgb(0, 134, 218), Color.FromArgb(255, 218, 0));
          break;

        case "DK":
          DrawNordicCross(g, r, Color.FromArgb(240, 26, 54), Color.White);
          break;

        case "FI":
          DrawNordicCross(g, r, Color.White, Color.FromArgb(14, 96, 224));
          break;

        case "NO":
          DrawNordicCross(g, r, Color.FromArgb(238, 28, 56), Color.White, Color.FromArgb(14, 72, 204));
          break;

        case "IS":
          DrawNordicCross(g, r, Color.FromArgb(14, 108, 226), Color.White, Color.FromArgb(245, 34, 54));
          break;

        case "CA":
          DrawCanada(g, r);
          break;

        case "AU":
          DrawCommonwealthBlue(g, r, Color.White);
          break;

        case "NZ":
          DrawCommonwealthBlue(g, r, Color.FromArgb(255, 38, 54));
          break;

        case "BR":
          DrawBrazil(g, r);
          break;

        case "MX":
          DrawVerticalTriband(g, r, Color.FromArgb(0, 162, 92), Color.White, Color.FromArgb(242, 32, 46));
          FillCircle(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, 3.0f, Color.FromArgb(156, 102, 48));
          break;

        case "AR":
          DrawHorizontalTriband(g, r, Color.FromArgb(106, 188, 255), Color.White, Color.FromArgb(106, 188, 255));
          FillCircle(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, 3.1f, Color.FromArgb(255, 198, 0));
          break;

        case "IN":
          DrawHorizontalTriband(g, r, Color.FromArgb(255, 156, 36), Color.White, Color.FromArgb(22, 174, 48));
          DrawCircleOutline(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, 3.2f, Color.FromArgb(14, 72, 224), 1.4f);
          break;

        case "TH":
          DrawHorizontalBands(g, r,
            (1f / 6f, Color.FromArgb(235, 34, 56)),
            (1f / 6f, Color.White),
            (2f / 6f, Color.FromArgb(32, 68, 176)),
            (1f / 6f, Color.White),
            (1f / 6f, Color.FromArgb(235, 34, 56)));
          break;

        case "VN":
          FillRect(g, r, Color.FromArgb(246, 34, 34));
          DrawStar(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, 6.8f, 2.7f, Color.FromArgb(255, 240, 0));
          break;

        case "TR":
          FillRect(g, r, Color.FromArgb(245, 24, 36));
          FillCircle(g, r.X + 12.6f, r.Y + r.Height / 2f, 6.4f, Color.White);
          FillCircle(g, r.X + 14.8f, r.Y + r.Height / 2f, 5.0f, Color.FromArgb(245, 24, 36));
          DrawStar(g, r.X + 21.2f, r.Y + r.Height / 2f, 3.5f, 1.4f, Color.White);
          break;

        case "MY":
          DrawMalaysia(g, r);
          break;

        case "PH":
          DrawPhilippines(g, r);
          break;

        case "CZ":
          DrawHorizontalBiband(g, r, Color.White, Color.FromArgb(242, 32, 42));
          FillPolygon(g, Color.FromArgb(18, 98, 214),
            new PointF(r.X, r.Y),
            new PointF(r.X + r.Width * 0.48f, r.Y + r.Height / 2f),
            new PointF(r.X, r.Bottom));
          break;

        case "PT":
          FillRect(g, new RectangleF(r.X, r.Y, r.Width * 0.4f, r.Height), Color.FromArgb(0, 156, 48));
          FillRect(g, new RectangleF(r.X + r.Width * 0.4f, r.Y, r.Width * 0.6f, r.Height), Color.FromArgb(252, 28, 28));
          FillCircle(g, r.X + r.Width * 0.4f, r.Y + r.Height / 2f, 4.4f, Color.FromArgb(255, 218, 0));
          break;

        case "GR":
          DrawGreece(g, r);
          break;

        case "IL":
          FillRect(g, r, Color.White);
          FillRect(g, new RectangleF(r.X, r.Y + 2.8f, r.Width, 3.6f), Color.FromArgb(14, 96, 232));
          FillRect(g, new RectangleF(r.X, r.Bottom - 6.4f, r.Width, 3.6f), Color.FromArgb(14, 96, 232));
          DrawStarOfDavid(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, 4.8f, Color.FromArgb(14, 96, 232));
          break;

        case "AE":
          DrawHorizontalTriband(g, r, Color.FromArgb(0, 168, 72), Color.White, Color.FromArgb(24, 24, 27));
          FillRect(g, new RectangleF(r.X, r.Y, 8.2f, r.Height), Color.FromArgb(252, 28, 28));
          break;

        case "CL":
          DrawHorizontalBiband(g, r, Color.White, Color.FromArgb(245, 36, 36));
          FillRect(g, new RectangleF(r.X, r.Y, 11.8f, r.Height / 2f), Color.FromArgb(16, 98, 232));
          DrawStar(g, r.X + 5.9f, r.Y + r.Height / 4f, 3.4f, 1.4f, Color.White);
          break;

        case "CO":
          DrawHorizontalBands(g, r,
            (0.50f, Color.FromArgb(255, 218, 0)),
            (0.25f, Color.FromArgb(16, 92, 224)),
            (0.25f, Color.FromArgb(245, 32, 46)));
          break;

        case "MO":
          FillRect(g, r, Color.FromArgb(0, 162, 126));
          FillCircle(g, r.X + r.Width / 2f, r.Y + r.Height / 2f + 1.8f, 5.2f, Color.White);
          FillCircle(g, r.X + r.Width / 2f, r.Y + 7.2f, 1.8f, Color.FromArgb(255, 228, 0));
          break;

        case "ZA":
          DrawSouthAfrica(g, r);
          break;

        default:
          DrawFallbackCodeFlag(g, r, code);
          break;
      }
    }
    finally
    {
      g.Clip = prevClip;
    }
  }

  private static void DrawUnitedStates(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.White);
    var stripeH = r.Height / 7f;
    for (var i = 0; i < 7; i += 2)
    {
      FillRect(g, new RectangleF(r.X, r.Y + i * stripeH, r.Width, stripeH + 0.35f), Color.FromArgb(242, 34, 52));
    }

    var canton = new RectangleF(r.X, r.Y, r.Width * 0.48f, stripeH * 4f);
    FillRect(g, canton, Color.FromArgb(24, 82, 206));

    using var starBrush = new SolidBrush(Color.White);
    for (var row = 0; row < 3; row++)
    {
      for (var col = 0; col < 4; col++)
      {
        var sx = canton.X + 2.0f + col * 3.3f;
        var sy = canton.Y + 2.0f + row * 4.2f;
        g.FillEllipse(starBrush, sx, sy, 2.0f, 2.0f);
      }
    }
  }

  private static void DrawChina(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.FromArgb(245, 32, 24));
    var gold = Color.FromArgb(255, 232, 0);
    DrawStar(g, r.X + 7.2f, r.Y + 7.8f, 4.6f, 1.9f, gold);
    FillCircle(g, r.X + 13.6f, r.Y + 4.0f, 1.4f, gold);
    FillCircle(g, r.X + 15.6f, r.Y + 6.8f, 1.4f, gold);
    FillCircle(g, r.X + 15.6f, r.Y + 10.6f, 1.4f, gold);
    FillCircle(g, r.X + 13.6f, r.Y + 13.4f, 1.4f, gold);
  }

  private static void DrawHongKong(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.FromArgb(245, 32, 36));
    var cx = r.X + r.Width / 2f;
    var cy = r.Y + r.Height / 2f;
    for (var i = 0; i < 5; i++)
    {
      var angle = -Math.PI / 2 + i * (2 * Math.PI / 5);
      var px = cx + (float)(Math.Cos(angle) * 4.6);
      var py = cy + (float)(Math.Sin(angle) * 4.6);
      FillCircle(g, px, py, 3.0f, Color.White);
    }
    FillCircle(g, cx, cy, 1.8f, Color.FromArgb(245, 32, 36));
  }

  private static void DrawTaiwan(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.FromArgb(252, 28, 28));
    var canton = new RectangleF(r.X, r.Y, r.Width * 0.52f, r.Height * 0.54f);
    FillRect(g, canton, Color.FromArgb(14, 78, 224));
    var cx = canton.X + canton.Width / 2f;
    var cy = canton.Y + canton.Height / 2f;
    DrawStar(g, cx, cy, 5.2f, 3.0f, Color.White, points: 8);
    FillCircle(g, cx, cy, 2.8f, Color.White);
  }

  private static void DrawSingapore(Graphics g, Rectangle r)
  {
    DrawHorizontalBiband(g, r, Color.FromArgb(252, 36, 54), Color.White);
    FillCircle(g, r.X + 7.4f, r.Y + 6.5f, 4.5f, Color.White);
    FillCircle(g, r.X + 9.2f, r.Y + 6.5f, 3.7f, Color.FromArgb(252, 36, 54));
    FillCircle(g, r.X + 12.6f, r.Y + 3.8f, 1.2f, Color.White);
    FillCircle(g, r.X + 15.0f, r.Y + 5.8f, 1.2f, Color.White);
    FillCircle(g, r.X + 10.4f, r.Y + 5.8f, 1.2f, Color.White);
    FillCircle(g, r.X + 11.4f, r.Y + 8.8f, 1.2f, Color.White);
    FillCircle(g, r.X + 14.2f, r.Y + 8.8f, 1.2f, Color.White);
  }

  private static void DrawSouthKorea(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.White);
    var cx = r.X + r.Width / 2f;
    var cy = r.Y + r.Height / 2f;
    var radius = 7.2f;
    var red = Color.FromArgb(252, 34, 54);
    var blue = Color.FromArgb(0, 102, 255);

    using (var redBrush = new SolidBrush(red))
      g.FillPie(redBrush, cx - radius, cy - radius, radius * 2, radius * 2, 180, 180);
    using (var blueBrush = new SolidBrush(blue))
      g.FillPie(blueBrush, cx - radius, cy - radius, radius * 2, radius * 2, 0, 180);
    FillCircle(g, cx - radius / 2f, cy, radius / 2f, red);
    FillCircle(g, cx + radius / 2f, cy, radius / 2f, blue);

    using var barPen = new Pen(Color.FromArgb(17, 24, 39), 2.2f);
    // Bold corner trigram strokes readable at 16x16.
    g.DrawLine(barPen, r.X + 2.8f, r.Y + 8.4f, r.X + 8.4f, r.Y + 2.8f);
    g.DrawLine(barPen, r.X + 5.4f, r.Y + 10.6f, r.X + 10.6f, r.Y + 5.4f);

    g.DrawLine(barPen, r.Right - 8.4f, r.Y + 2.8f, r.Right - 2.8f, r.Y + 8.4f);
    g.DrawLine(barPen, r.Right - 10.6f, r.Y + 5.4f, r.Right - 5.4f, r.Y + 10.6f);

    g.DrawLine(barPen, r.X + 2.8f, r.Bottom - 8.4f, r.X + 8.4f, r.Bottom - 2.8f);
    g.DrawLine(barPen, r.X + 5.4f, r.Bottom - 10.6f, r.X + 10.6f, r.Bottom - 5.4f);

    g.DrawLine(barPen, r.Right - 8.4f, r.Bottom - 2.8f, r.Right - 2.8f, r.Bottom - 8.4f);
  }

  private static void DrawUnitedKingdom(Graphics g, Rectangle r)
  {
    var blue = Color.FromArgb(14, 78, 212);
    var red = Color.FromArgb(248, 26, 48);
    FillRect(g, r, blue);

    using (var whiteDiag = new Pen(Color.White, 5.0f))
    {
      g.DrawLine(whiteDiag, r.X, r.Y, r.Right, r.Bottom);
      g.DrawLine(whiteDiag, r.Right, r.Y, r.X, r.Bottom);
    }
    using (var redDiag = new Pen(red, 2.2f))
    {
      g.DrawLine(redDiag, r.X, r.Y, r.Right, r.Bottom);
      g.DrawLine(redDiag, r.Right, r.Y, r.X, r.Bottom);
    }

    var cx = r.X + r.Width / 2f;
    var cy = r.Y + r.Height / 2f;
    FillRect(g, new RectangleF(cx - 3.8f, r.Y, 7.6f, r.Height), Color.White);
    FillRect(g, new RectangleF(r.X, cy - 3.8f, r.Width, 7.6f), Color.White);
    FillRect(g, new RectangleF(cx - 2.2f, r.Y, 4.4f, r.Height), red);
    FillRect(g, new RectangleF(r.X, cy - 2.2f, r.Width, 4.4f), red);
  }

  private static void DrawCanada(Graphics g, Rectangle r)
  {
    var red = Color.FromArgb(252, 24, 34);
    FillRect(g, r, Color.White);
    FillRect(g, new RectangleF(r.X, r.Y, 8.0f, r.Height), red);
    FillRect(g, new RectangleF(r.Right - 8.0f, r.Y, 8.0f, r.Height), red);

    var cx = r.X + r.Width / 2f;
    var cy = r.Y + r.Height / 2f;
    FillPolygon(g, red,
      new PointF(cx, cy - 7.0f),
      new PointF(cx + 2.2f, cy - 2.8f),
      new PointF(cx + 6.2f, cy - 1.8f),
      new PointF(cx + 3.0f, cy + 2.2f),
      new PointF(cx + 1.0f, cy + 2.8f),
      new PointF(cx + 1.0f, cy + 6.8f),
      new PointF(cx - 1.0f, cy + 6.8f),
      new PointF(cx - 1.0f, cy + 2.8f),
      new PointF(cx - 3.0f, cy + 2.2f),
      new PointF(cx - 6.2f, cy - 1.8f),
      new PointF(cx - 2.2f, cy - 2.8f));
  }

  private static void DrawCommonwealthBlue(Graphics g, Rectangle r, Color starColor)
  {
    FillRect(g, r, Color.FromArgb(14, 78, 212));
    var canton = new Rectangle(r.X, r.Y, r.Width / 2, r.Height / 2);
    DrawUnitedKingdom(g, canton);

    FillCircle(g, r.X + 24.0f, r.Y + 6.5f, 1.8f, starColor);
    FillCircle(g, r.X + 27.5f, r.Y + 11.8f, 1.6f, starColor);
    FillCircle(g, r.X + 21.5f, r.Y + 13.0f, 1.5f, starColor);
    FillCircle(g, r.X + 24.2f, r.Y + 19.0f, 1.9f, starColor);
    if (starColor == Color.White)
      FillCircle(g, r.X + 8.0f, r.Y + 19.5f, 2.6f, Color.White);
  }

  private static void DrawBrazil(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.FromArgb(0, 184, 76));
    var cx = r.X + r.Width / 2f;
    var cy = r.Y + r.Height / 2f;
    FillPolygon(g, Color.FromArgb(255, 228, 0),
      new PointF(cx, r.Y + 2.4f),
      new PointF(r.Right - 3.0f, cy),
      new PointF(cx, r.Bottom - 2.4f),
      new PointF(r.X + 3.0f, cy));
    FillCircle(g, cx, cy, 5.2f, Color.FromArgb(14, 78, 214));
    using var bandPen = new Pen(Color.White, 1.5f);
    g.DrawLine(bandPen, cx - 4.6f, cy - 0.6f, cx + 4.6f, cy + 1.2f);
  }

  private static void DrawMalaysia(Graphics g, Rectangle r)
  {
    FillRect(g, r, Color.White);
    var stripeH = r.Height / 7f;
    for (var i = 0; i < 7; i += 2)
      FillRect(g, new RectangleF(r.X, r.Y + i * stripeH, r.Width, stripeH + 0.35f), Color.FromArgb(245, 28, 36));

    var canton = new RectangleF(r.X, r.Y, r.Width * 0.52f, stripeH * 4f);
    FillRect(g, canton, Color.FromArgb(14, 68, 208));
    var gold = Color.FromArgb(255, 220, 0);
    FillCircle(g, canton.X + 6.2f, canton.Y + canton.Height / 2f, 4.2f, gold);
    FillCircle(g, canton.X + 8.0f, canton.Y + canton.Height / 2f, 3.3f, Color.FromArgb(14, 68, 208));
    FillCircle(g, canton.X + 12.2f, canton.Y + canton.Height / 2f, 2.2f, gold);
  }

  private static void DrawPhilippines(Graphics g, Rectangle r)
  {
    DrawHorizontalBiband(g, r, Color.FromArgb(16, 98, 232), Color.FromArgb(245, 32, 46));
    FillPolygon(g, Color.White,
      new PointF(r.X, r.Y),
      new PointF(r.X + 14.5f, r.Y + r.Height / 2f),
      new PointF(r.X, r.Bottom));
    FillCircle(g, r.X + 5.2f, r.Y + r.Height / 2f, 3.2f, Color.FromArgb(255, 216, 0));
  }

  private static void DrawGreece(Graphics g, Rectangle r)
  {
    var blue = Color.FromArgb(18, 122, 235);
    FillRect(g, r, Color.White);
    var stripeH = r.Height / 7f;
    for (var i = 0; i < 7; i += 2)
      FillRect(g, new RectangleF(r.X, r.Y + i * stripeH, r.Width, stripeH + 0.35f), blue);

    var canton = new RectangleF(r.X, r.Y, 13.5f, stripeH * 4f);
    FillRect(g, canton, blue);
    FillRect(g, new RectangleF(canton.X + canton.Width / 2f - 1.5f, canton.Y, 3.0f, canton.Height), Color.White);
    FillRect(g, new RectangleF(canton.X, canton.Y + canton.Height / 2f - 1.5f, canton.Width, 3.0f), Color.White);
  }

  private static void DrawSouthAfrica(Graphics g, Rectangle r)
  {
    DrawHorizontalBiband(g, r, Color.FromArgb(252, 48, 42), Color.FromArgb(16, 86, 224));
    using var whitePen = new Pen(Color.White, 7.2f);
    g.DrawLine(whitePen, r.X, r.Y, r.X + 13f, r.Y + r.Height / 2f);
    g.DrawLine(whitePen, r.X, r.Bottom, r.X + 13f, r.Y + r.Height / 2f);
    g.DrawLine(whitePen, r.X + 13f, r.Y + r.Height / 2f, r.Right, r.Y + r.Height / 2f);

    using var greenPen = new Pen(Color.FromArgb(0, 174, 96), 4.4f);
    g.DrawLine(greenPen, r.X, r.Y, r.X + 13f, r.Y + r.Height / 2f);
    g.DrawLine(greenPen, r.X, r.Bottom, r.X + 13f, r.Y + r.Height / 2f);
    g.DrawLine(greenPen, r.X + 13f, r.Y + r.Height / 2f, r.Right, r.Y + r.Height / 2f);

    FillPolygon(g, Color.FromArgb(255, 204, 0),
      new PointF(r.X, r.Y + 3.4f),
      new PointF(r.X + 9.4f, r.Y + r.Height / 2f),
      new PointF(r.X, r.Bottom - 3.4f));
    FillPolygon(g, Color.FromArgb(20, 20, 24),
      new PointF(r.X, r.Y + 5.8f),
      new PointF(r.X + 7.2f, r.Y + r.Height / 2f),
      new PointF(r.X, r.Bottom - 5.8f));
  }

  private static void DrawFallbackCodeFlag(Graphics g, Rectangle r, string code)
  {
    FillRect(g, r, Color.FromArgb(37, 99, 235));
    var text = code.Length > 2 ? code[..2] : code;
    using var font = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
    using var format = new StringFormat
    {
      Alignment = StringAlignment.Center,
      LineAlignment = StringAlignment.Center,
    };
    using var brush = new SolidBrush(Color.White);
    g.DrawString(text, font, brush, new RectangleF(r.X, r.Y, r.Width, r.Height), format);
  }

  private static void DrawHorizontalBiband(Graphics g, Rectangle r, Color top, Color bottom)
  {
    var half = r.Height / 2f;
    FillRect(g, new RectangleF(r.X, r.Y, r.Width, half + 0.35f), top);
    FillRect(g, new RectangleF(r.X, r.Y + half, r.Width, half + 0.35f), bottom);
  }

  private static void DrawHorizontalTriband(Graphics g, Rectangle r, Color top, Color middle, Color bottom)
  {
    var band = r.Height / 3f;
    FillRect(g, new RectangleF(r.X, r.Y, r.Width, band + 0.35f), top);
    FillRect(g, new RectangleF(r.X, r.Y + band, r.Width, band + 0.35f), middle);
    FillRect(g, new RectangleF(r.X, r.Y + band * 2f, r.Width, band + 0.55f), bottom);
  }

  private static void DrawHorizontalBands(Graphics g, Rectangle r, params (float Ratio, Color Color)[] bands)
  {
    var y = (float)r.Y;
    foreach (var (ratio, color) in bands)
    {
      var h = r.Height * ratio;
      FillRect(g, new RectangleF(r.X, y, r.Width, h + 0.45f), color);
      y += h;
    }
  }

  private static void DrawVerticalTriband(Graphics g, Rectangle r, Color left, Color middle, Color right)
  {
    var band = r.Width / 3f;
    FillRect(g, new RectangleF(r.X, r.Y, band + 0.35f, r.Height), left);
    FillRect(g, new RectangleF(r.X + band, r.Y, band + 0.35f, r.Height), middle);
    FillRect(g, new RectangleF(r.X + band * 2f, r.Y, band + 0.55f, r.Height), right);
  }

  private static void DrawNordicCross(Graphics g, Rectangle r, Color bg, Color cross, Color? innerCross = null)
  {
    FillRect(g, r, bg);
    var crossX = r.X + r.Width * 0.34f;
    var crossY = r.Y + r.Height / 2f;
    var outerW = innerCross.HasValue ? 6.2f : 4.6f;

    FillRect(g, new RectangleF(crossX - outerW / 2f, r.Y, outerW, r.Height), cross);
    FillRect(g, new RectangleF(r.X, crossY - outerW / 2f, r.Width, outerW), cross);

    if (innerCross is { } inner)
    {
      var innerW = 3.2f;
      FillRect(g, new RectangleF(crossX - innerW / 2f, r.Y, innerW, r.Height), inner);
      FillRect(g, new RectangleF(r.X, crossY - innerW / 2f, r.Width, innerW), inner);
    }
  }

  private static void DrawStar(Graphics g, float cx, float cy, float outerR, float innerR, Color color, int points = 5)
  {
    var verts = new PointF[points * 2];
    for (var i = 0; i < verts.Length; i++)
    {
      var radius = i % 2 == 0 ? outerR : innerR;
      var angle = -Math.PI / 2 + i * Math.PI / points;
      verts[i] = new PointF(cx + (float)(Math.Cos(angle) * radius), cy + (float)(Math.Sin(angle) * radius));
    }

    FillPolygon(g, color, verts);
  }

  private static void DrawStarOfDavid(Graphics g, float cx, float cy, float radius, Color color)
  {
    using var pen = new Pen(color, 1.35f);
    var up = new PointF[3];
    var down = new PointF[3];
    for (var i = 0; i < 3; i++)
    {
      var a1 = -Math.PI / 2 + i * (2 * Math.PI / 3);
      var a2 = Math.PI / 2 + i * (2 * Math.PI / 3);
      up[i] = new PointF(cx + (float)(Math.Cos(a1) * radius), cy + (float)(Math.Sin(a1) * radius));
      down[i] = new PointF(cx + (float)(Math.Cos(a2) * radius), cy + (float)(Math.Sin(a2) * radius));
    }

    g.DrawPolygon(pen, up);
    g.DrawPolygon(pen, down);
  }

  private static void FillRect(Graphics g, RectangleF rect, Color color)
  {
    using var brush = new SolidBrush(color);
    g.FillRectangle(brush, rect);
  }

  private static void FillCircle(Graphics g, float cx, float cy, float r, Color color)
  {
    using var brush = new SolidBrush(color);
    g.FillEllipse(brush, cx - r, cy - r, r * 2f, r * 2f);
  }

  private static void DrawCircleOutline(Graphics g, float cx, float cy, float r, Color color, float width)
  {
    using var pen = new Pen(color, width);
    g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
  }

  private static void FillPolygon(Graphics g, Color color, params PointF[] points)
  {
    using var brush = new SolidBrush(color);
    g.FillPolygon(brush, points);
  }
}
