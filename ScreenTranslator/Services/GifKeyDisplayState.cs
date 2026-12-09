using System.Diagnostics;

namespace ScreenTranslator.Services;

// Keeps only the current gesture, never an accumulated typing history.
internal sealed class GifKeyDisplayState
{
  internal static readonly TimeSpan DisplayDuration = TimeSpan.FromMilliseconds(1000);

  private readonly object _gate = new();
  private readonly Func<TimeSpan> _getTime;
  private readonly HashSet<int> _pressedKeys = [];
  private string? _text;
  private TimeSpan _expiresAt;
  private int? _gestureKey;
  private bool _enabled = true;

  internal GifKeyDisplayState(Func<TimeSpan>? getTime = null)
  {
    var stopwatch = Stopwatch.StartNew();
    _getTime = getTime ?? (() => stopwatch.Elapsed);
  }

  internal bool Enabled
  {
    get
    {
      lock (_gate)
      {
        return _enabled;
      }
    }
    set
    {
      lock (_gate)
      {
        _enabled = value;
        Clear();
      }
    }
  }

  internal void SeedPressedModifier(int virtualKey)
  {
    lock (_gate)
    {
      if (IsModifier(virtualKey))
      {
        _pressedKeys.Add(virtualKey);
      }
    }
  }

  internal void OnKeyChanged(int virtualKey, bool isDown)
  {
    lock (_gate)
    {
      if (!_enabled)
      {
        return;
      }

      if (!isDown)
      {
        if (_pressedKeys.Remove(virtualKey))
        {
          _expiresAt = _getTime() + DisplayDuration;
        }
        return;
      }

      _pressedKeys.Add(virtualKey);
      var label = GetKeyLabel(virtualKey);
      if (label is null)
      {
        return;
      }

      var parts = new List<string>(5);
      if (IsPressed(0x11, 0xA2, 0xA3))
      {
        parts.Add("Ctrl");
      }
      if (IsPressed(0x12, 0xA4, 0xA5))
      {
        parts.Add("Alt");
      }
      if (IsPressed(0x10, 0xA0, 0xA1))
      {
        parts.Add("Shift");
      }
      if (IsPressed(0x5B, 0x5C))
      {
        parts.Add("Win");
      }
      if (!IsModifier(virtualKey))
      {
        parts.Add(label);
      }

      _text = string.Join(" + ", parts);
      _gestureKey = virtualKey;
      _expiresAt = _getTime() + DisplayDuration;
    }
  }

  internal string? GetText()
  {
    lock (_gate)
    {
      return _enabled && ((_gestureKey is int key && _pressedKeys.Contains(key)) || _getTime() <= _expiresAt) ? _text : null;
    }
  }

  internal void Reset()
  {
    lock (_gate)
    {
      Clear();
    }
  }

  private void Clear()
  {
    _pressedKeys.Clear();
    _text = null;
    _gestureKey = null;
    _expiresAt = TimeSpan.Zero;
  }

  private bool IsPressed(params int[] keys) => keys.Any(_pressedKeys.Contains);

  private static bool IsModifier(int key) => key is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;

  internal static string? GetKeyLabel(int key)
  {
    if (key is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A)
    {
      return ((char)key).ToString();
    }
    if (key is >= 0x70 and <= 0x87)
    {
      return $"F{key - 0x6F}";
    }
    if (key is >= 0x60 and <= 0x69)
    {
      return $"Num {key - 0x60}";
    }

    return key switch
    {
      0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x13 => "Pause",
      0x14 => "Caps Lock", 0x1B => "Esc", 0x20 => "Space",
      0x21 => "Page Up", 0x22 => "Page Down", 0x23 => "End", 0x24 => "Home",
      0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
      0x2C => "Print Screen", 0x2D => "Insert", 0x2E => "Delete", 0x5D => "Menu",
      0x10 or 0xA0 or 0xA1 => "Shift", 0x11 or 0xA2 or 0xA3 => "Ctrl",
      0x12 or 0xA4 or 0xA5 => "Alt", 0x5B or 0x5C => "Win",
      0x6A => "Num *", 0x6B => "Num +", 0x6D => "Num -", 0x6E => "Num .", 0x6F => "Num /",
      0x90 => "Num Lock", 0x91 => "Scroll Lock",
      0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".",
      0xBF => "/", 0xC0 => "`", 0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
      _ => null,
    };
  }
}
