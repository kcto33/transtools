namespace ScreenTranslator.Models;

public enum ClipboardHistoryEntryKind
{
  Text,
  Image,
}

public sealed record ClipboardHistoryEntry(
  ClipboardHistoryEntryKind Kind,
  string? Text,
  byte[]? ImagePngBytes,
  string? ImageHash,
  int ImageWidth,
  int ImageHeight)
{
  public static ClipboardHistoryEntry FromText(string text) =>
    new(ClipboardHistoryEntryKind.Text, text, null, null, 0, 0);

  public static ClipboardHistoryEntry FromImage(byte[] pngBytes, string hash, int width, int height) =>
    new(ClipboardHistoryEntryKind.Image, null, pngBytes, hash, width, height);
}
