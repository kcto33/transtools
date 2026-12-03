using System.Text.Json.Serialization;

namespace ScreenTranslator.Models;

public sealed class BubbleSkin
{
  public int Version { get; set; } = 1;
  public string Name { get; set; } = string.Empty;

  [JsonRequired]
  public BubbleSettings Appearance { get; set; } = new();
}
