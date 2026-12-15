using System.Text;

namespace BdvEngine.Terminal;

/// <summary>Mouse events a view reports (<see cref="TerminalEmulator.MouseReport"/>).</summary>
public enum MouseAction
{
    Press, Release, Move, WheelUp, WheelDown, WheelLeft, WheelRight
}

// [lx-term] What the terminal sends to the program: keys (xterm's encoding), paste, mouse reports, focus.
public sealed partial class TerminalEmulator
{
    /// <summary>Alt (Option on a Mac) + key sends ESC + the key (meta), like a Linux terminal. False: the character the
    /// layout gives (keypress) goes through instead.</summary>
    public bool AltIsMeta { get; set; } = true;
    /// <summary>What Shift+Enter sends (default "\r", like VTE / xterm). Claude Code reads "\x1b\r" (Alt+Enter) as a newline
    /// in its prompt; set that to make Shift+Enter insert one.</summary>
    public string ShiftEnter { get; set; } = "\r";

    /// <summary>The bytes a key press sends (DOM <c>KeyboardEvent</c> fields), or null when the key produces text that comes
    /// through <see cref="EncodeText"/> (plain / shifted printable keys) or is not the terminal's (Cmd / Meta shortcuts).
    /// <paramref name="key"/> is the DOM key ("a", "A", "Enter", "ArrowUp", "F5" …), <paramref name="code"/> the physical
    /// key ("KeyA", "Numpad5" …), <paramref name="location"/> 3 = the numeric keypad.</summary>
    public string? EncodeKey(string key, string code, bool shift, bool ctrl, bool alt, bool meta, int location = 0)
    {
        if (meta)
            return null;                                       // Cmd / Super shortcuts belong to the host
        int mod = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        string esc = alt && AltIsMeta ? "\x1b" : "";
        string? Csi(string final, string? num = null)
        {
            if (mod == 1)
                return num == null ? (ApplicationCursorKeys && final.Length == 1 && "ABCDHF".Contains(final) ? "\x1bO" + final : "\x1b[" + final) : $"\x1b[{num}~";
            return num == null ? $"\x1b[1;{mod}{final}" : $"\x1b[{num};{mod}~";
        }
        // application keypad
        if (location == 3 && ApplicationKeypad && !ctrl && !alt)
        {
            string? kp = code switch
            {
                "Numpad0" => "p",
                "Numpad1" => "q",
                "Numpad2" => "r",
                "Numpad3" => "s",
                "Numpad4" => "t",
                "Numpad5" => "u",
                "Numpad6" => "v",
                "Numpad7" => "w",
                "Numpad8" => "x",
                "Numpad9" => "y",
                "NumpadDecimal" => "n",
                "NumpadAdd" => "k",
                "NumpadSubtract" => "m",
                "NumpadMultiply" => "j",
                "NumpadDivide" => "o",
                "NumpadEnter" => "M",
                "NumpadEqual" => "X",
                _ => null,
            };
            if (kp != null)
                return "\x1bO" + kp;
        }
        switch (key)
        {
            case "ArrowUp":
                return Csi("A");
            case "ArrowDown":
                return Csi("B");
            case "ArrowRight":
                return Csi("C");
            case "ArrowLeft":
                return Csi("D");
            case "Home":
                return Csi("H");
            case "End":
                return Csi("F");
            case "Insert":
                return Csi("~", "2");
            case "Delete":
                return Csi("~", "3");
            case "PageUp":
                return Csi("~", "5");
            case "PageDown":
                return Csi("~", "6");
            case "F1":
                return mod == 1 ? "\x1bOP" : $"\x1b[1;{mod}P";
            case "F2":
                return mod == 1 ? "\x1bOQ" : $"\x1b[1;{mod}Q";
            case "F3":
                return mod == 1 ? "\x1bOR" : $"\x1b[1;{mod}R";
            case "F4":
                return mod == 1 ? "\x1bOS" : $"\x1b[1;{mod}S";
            case "F5":
                return Csi("~", "15");
            case "F6":
                return Csi("~", "17");
            case "F7":
                return Csi("~", "18");
            case "F8":
                return Csi("~", "19");
            case "F9":
                return Csi("~", "20");
            case "F10":
                return Csi("~", "21");
            case "F11":
                return Csi("~", "23");
            case "F12":
                return Csi("~", "24");
            case "Enter":
                return shift && !ctrl && !alt ? ShiftEnter : esc + (NewLineMode ? "\r\n" : "\r");
            case "Tab":
                return shift ? "\x1b[Z" : esc + "\t";
            case "Backspace":
                if (ctrl)
                    return esc + "\x08";
                return esc + (BackarrowSendsBs ? "\x08" : "\x7f");
            case "Escape":
                return esc + "\x1b";
        }
        if (key.Length == 0 || key.Length > 2)
            return null;          // modifiers alone, dead keys, unidentified
        int ch = char.ConvertToUtf32(key, 0);
        if (ctrl)
        {
            int c = CtrlCode(ch, code);
            if (c >= 0)
                return esc + (char)c;
            return null;
        }
        if (alt && AltIsMeta)
            return "\x1b" + key;                   // meta: ESC + the key (US layout from the DOM key)
        return null;                                                 // plain text: keypress → EncodeText
    }

    /// <summary>xterm's Ctrl + key control characters (-1 = none).</summary>
    private static int CtrlCode(int ch, string code)
    {
        if (ch >= 'a' && ch <= 'z')
            return ch - 'a' + 1;
        if (ch >= 'A' && ch <= 'Z')
            return ch - 'A' + 1;
        switch (ch)
        {
            case '@' or ' ' or '2' or '`':
                return 0;
            case '[' or '3' or '{':
                return 0x1B;
            case '\\' or '4' or '|':
                return 0x1C;
            case ']' or '5' or '}':
                return 0x1D;
            case '^' or '6' or '~':
                return 0x1E;
            case '_' or '7' or '-' or '/':
                return 0x1F;
            case '8' or '?':
                return 0x7F;
        }
        return code == "Space" ? 0 : -1;
    }

    /// <summary>Typed text (a DOM keypress / input): UTF-8.</summary>
    public byte[] EncodeText(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>Send a key press to the program (<see cref="Data"/>); returns false when the key is not the terminal's
    /// (see <see cref="EncodeKey"/>).</summary>
    public bool SendKey(string key, string code, bool shift, bool ctrl, bool alt, bool meta, int location = 0)
    {
        var s = EncodeKey(key, code, shift, ctrl, alt, meta, location);
        if (s == null)
            return false;
        Input(s);
        return true;
    }

    /// <summary>Paste text: line ends become CR, wrapped in ESC[200~ … ESC[201~ when the program enabled bracketed paste
    /// (an end marker inside the text is removed, so pasted text can't end the paste early).</summary>
    public void Paste(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        text = text.Replace("\r\n", "\r").Replace('\n', '\r');
        if (BracketedPaste)
            Input("\x1b[200~" + text.Replace("\x1b[201~", "") + "\x1b[201~");
        else
            Input(text);
    }

    /// <summary>Tell the program the view gained / lost focus (when it asked: DECSET 1004).</summary>
    public void FocusChanged(bool focused)
    {
        if (FocusEvents)
            Input(focused ? "\x1b[I" : "\x1b[O");
    }

    /// <summary>Encode a mouse event for the program, or null when it did not ask for this kind (see <see cref="MouseTracking"/>).
    /// <paramref name="button"/>: 0 left, 1 middle, 2 right; for <see cref="MouseAction.Move"/> the button held (-1 none).
    /// <paramref name="col"/> / <paramref name="row"/> 0-based cells; <paramref name="px"/> / <paramref name="py"/> pixels
    /// (SGR-pixels mode).</summary>
    public string? EncodeMouse(MouseAction action, int button, int col, int row, bool shift = false, bool alt = false, bool ctrl = false, int px = 0, int py = 0)
    {
        var mode = MouseTracking;
        if (mode == MouseTracking.None)
            return null;
        if (mode == MouseTracking.X10 && action != MouseAction.Press)
            return null;
        if (action == MouseAction.Move)
        {
            if (mode == MouseTracking.Normal)
                return null;
            if (mode == MouseTracking.ButtonEvent && button < 0)
                return null;
        }
        int cb = action switch
        {
            MouseAction.WheelUp => 64,
            MouseAction.WheelDown => 65,
            MouseAction.WheelLeft => 66,
            MouseAction.WheelRight => 67,
            MouseAction.Move => (button < 0 ? 3 : button) + 32,
            _ => Math.Clamp(button, 0, 2),
        };
        if (mode != MouseTracking.X10)
            cb |= (shift ? 4 : 0) | (alt ? 8 : 0) | (ctrl ? 16 : 0);
        bool release = action == MouseAction.Release;
        int x = col + 1, y = row + 1;
        switch (MouseEncoding)
        {
            case MouseEncoding.Sgr:
                return $"\x1b[<{cb};{x};{y}{(release ? 'm' : 'M')}";
            case MouseEncoding.SgrPixels:
                return $"\x1b[<{cb};{px + 1};{py + 1}{(release ? 'm' : 'M')}";
            case MouseEncoding.Urxvt:
                if (release)
                    cb = (cb & ~3) | 3;
                return $"\x1b[{cb + 32};{x};{y}M";
            case MouseEncoding.Utf8:
                if (release)
                    cb = (cb & ~3) | 3;
                if (x > 2015 || y > 2015)
                    return null;
                return "\x1b[M" + (char)(cb + 32) + (char)(x + 32) + (char)(y + 32);
            default:
                if (release)
                    cb = (cb & ~3) | 3;
                if (x > 223 || y > 223)
                    return null;
                // (bytes above 0x7F: Latin-1, sent as raw bytes by MouseReport)
                return "\x1b[M" + (char)(cb + 32) + (char)(x + 32) + (char)(y + 32);
        }
    }

    /// <summary>Send a mouse event to the program when it asked for it; returns whether it did.</summary>
    public bool MouseReport(MouseAction action, int button, int col, int row, bool shift = false, bool alt = false, bool ctrl = false, int px = 0, int py = 0)
    {
        var s = EncodeMouse(action, button, col, row, shift, alt, ctrl, px, py);
        if (s == null)
            return false;
        if (MouseEncoding == MouseEncoding.Default)
        {
            // X10 coordinates are single bytes (not UTF-8)
            var b = new byte[s.Length];
            for (int i = 0; i < s.Length; i++)
                b[i] = (byte)s[i];
            Input(b);
        }
        else
            Input(s);
        return true;
    }
}
