namespace BdvEngine.Dom;

/// <summary>Engine <see cref="Key"/> → KeyboardEvent <c>key</c> (US layout, shift-aware), <c>code</c>, legacy <c>keyCode</c>
/// and <c>location</c>.</summary>
internal static class KeyNames
{
    public static (string key, string code, int keyCode, int location) Of(Key k, bool shift)
    {
        if (k >= Key.A && k <= Key.Z)
        {
            char c = (char)('a' + (k - Key.A));
            return (shift ? char.ToUpperInvariant(c).ToString() : c.ToString(), "Key" + char.ToUpperInvariant(c), char.ToUpperInvariant(c), 0);
        }
        if (k >= Key.Number0 && k <= Key.Number9)
        {
            int d = k - Key.Number0;
            const string shifted = ")!@#$%^&*(";
            return (shift ? shifted[d].ToString() : d.ToString(), "Digit" + d, 48 + d, 0);
        }
        if (k >= Key.F1 && k <= Key.F12)
        {
            int n = k - Key.F1 + 1;
            return ("F" + n, "F" + n, 111 + n, 0);
        }
        if (k >= Key.Keypad0 && k <= Key.Keypad9)
        {
            int d = k - Key.Keypad0;
            return (d.ToString(), "Numpad" + d, 96 + d, 3);
        }
        return k switch
        {
            Key.Space => (" ", "Space", 32, 0),
            Key.Apostrophe => (shift ? "\"" : "'", "Quote", 222, 0),
            Key.Comma => (shift ? "<" : ",", "Comma", 188, 0),
            Key.Minus => (shift ? "_" : "-", "Minus", 189, 0),
            Key.Period => (shift ? ">" : ".", "Period", 190, 0),
            Key.Slash => (shift ? "?" : "/", "Slash", 191, 0),
            Key.Semicolon => (shift ? ":" : ";", "Semicolon", 186, 0),
            Key.Equal => (shift ? "+" : "=", "Equal", 187, 0),
            Key.LeftBracket => (shift ? "{" : "[", "BracketLeft", 219, 0),
            Key.Backslash => (shift ? "|" : "\\", "Backslash", 220, 0),
            Key.RightBracket => (shift ? "}" : "]", "BracketRight", 221, 0),
            Key.GraveAccent => (shift ? "~" : "`", "Backquote", 192, 0),
            Key.Escape => ("Escape", "Escape", 27, 0),
            Key.Enter => ("Enter", "Enter", 13, 0),
            Key.Tab => ("Tab", "Tab", 9, 0),
            Key.Backspace => ("Backspace", "Backspace", 8, 0),
            Key.Insert => ("Insert", "Insert", 45, 0),
            Key.Delete => ("Delete", "Delete", 46, 0),
            Key.Right => ("ArrowRight", "ArrowRight", 39, 0),
            Key.Left => ("ArrowLeft", "ArrowLeft", 37, 0),
            Key.Down => ("ArrowDown", "ArrowDown", 40, 0),
            Key.Up => ("ArrowUp", "ArrowUp", 38, 0),
            Key.PageUp => ("PageUp", "PageUp", 33, 0),
            Key.PageDown => ("PageDown", "PageDown", 34, 0),
            Key.Home => ("Home", "Home", 36, 0),
            Key.End => ("End", "End", 35, 0),
            Key.CapsLock => ("CapsLock", "CapsLock", 20, 0),
            Key.ScrollLock => ("ScrollLock", "ScrollLock", 145, 0),
            Key.NumLock => ("NumLock", "NumLock", 144, 0),
            Key.PrintScreen => ("PrintScreen", "PrintScreen", 44, 0),
            Key.Pause => ("Pause", "Pause", 19, 0),
            Key.KeypadDecimal => (".", "NumpadDecimal", 110, 3),
            Key.KeypadDivide => ("/", "NumpadDivide", 111, 3),
            Key.KeypadMultiply => ("*", "NumpadMultiply", 106, 3),
            Key.KeypadSubtract => ("-", "NumpadSubtract", 109, 3),
            Key.KeypadAdd => ("+", "NumpadAdd", 107, 3),
            Key.KeypadEnter => ("Enter", "NumpadEnter", 13, 3),
            Key.KeypadEqual => ("=", "NumpadEqual", 187, 3),
            Key.ShiftLeft => ("Shift", "ShiftLeft", 16, 1),
            Key.ShiftRight => ("Shift", "ShiftRight", 16, 2),
            Key.ControlLeft => ("Control", "ControlLeft", 17, 1),
            Key.ControlRight => ("Control", "ControlRight", 17, 2),
            Key.AltLeft => ("Alt", "AltLeft", 18, 1),
            Key.AltRight => ("Alt", "AltRight", 18, 2),
            Key.SuperLeft => ("Meta", "MetaLeft", 91, 1),
            Key.SuperRight => ("Meta", "MetaRight", 92, 2),
            Key.Menu => ("ContextMenu", "ContextMenu", 93, 0),
            _ => ("Unidentified", "", 0, 0),
        };
    }
}
