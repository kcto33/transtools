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
  int ImageHeight,
  bool IsPinned = false)
{
  public static ClipboardHistoryEntry FromText(string text, bool isPinned = false) =>
    new(ClipboardHistoryEntryKind.Text, text, null, null, 0, 0, isPinned);

  public static ClipboardHistoryEntry FromImage(byte[] pngBytes, string hash, int width, int height, bool isPinned = false) =>
    new(ClipboardHistoryEntryKind.Image, null, pngBytes, hash, width, height, isPinned);
}
