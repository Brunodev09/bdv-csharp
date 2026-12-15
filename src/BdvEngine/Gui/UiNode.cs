using System.Collections.Generic;

namespace BdvEngine.Gui;

/// <summary>
/// JSON schema for a single UI element. One tree per file. Every
/// property is optional and takes a sensible default; the type
/// discriminator picks which widget to construct.
///
/// Colours parse as <c>"#RRGGBB"</c> or <c>"#RRGGBBAA"</c>. Anchor
/// parses as the string form of the <see cref="Anchor"/> enum
/// (<c>"BottomCenter"</c>, <c>"TopRight"</c>, ...). Event names on
/// <see cref="OnClick"/> are looked up in a
/// <see cref="UiEventRegistry"/> the game code populates.
/// </summary>
public sealed class UiNode
{
    public string Type { get; set; } = "Panel";
    public string? Name
    {
        get; set;
    }

    // Rect + anchor.
    public float X
    {
        get; set;
    }
    public float Y
    {
        get; set;
    }
    public float Width
    {
        get; set;
    }
    public float Height
    {
        get; set;
    }
    public string? Anchor
    {
        get; set;
    }
    public bool? Visible
    {
        get; set;
    }
    public bool? Pickable
    {
        get; set;
    }

    // Panel-only.
    public string? Background
    {
        get; set;
    }
    public string? Border
    {
        get; set;
    }
    public float? BorderThickness
    {
        get; set;
    }

    // Label-only.
    public string? Text
    {
        get; set;
    }
    public float? Scale
    {
        get; set;
    }
    public string? Color
    {
        get; set;
    }
    public string? Align
    {
        get; set;
    }   // "Left" | "Center" | "Right"
    public bool? Wrap
    {
        get; set;
    }
    public bool? AutoFit
    {
        get; set;
    }
    public bool? Rich
    {
        get; set;
    }

    // Button-only.
    public string? OnClick
    {
        get; set;
    }
    public string? ColorIdle
    {
        get; set;
    }
    public string? ColorHover
    {
        get; set;
    }
    public string? ColorPressed
    {
        get; set;
    }

    // ProgressBar-only.
    public float? Max
    {
        get; set;
    }
    public float? Value
    {
        get; set;
    }
    public string? Fill
    {
        get; set;
    }

    // ScrollView-only.
    public float? ContentHeight
    {
        get; set;
    }

    // ── Flex / Grid layout properties ─────────────────────────

    /// <summary>Layout mode for a container's children: <c>"absolute"</c>
    /// (default, positions from x/y like today), <c>"row"</c> (Flex
    /// row), <c>"column"</c> (Flex column), or <c>"grid"</c>.</summary>
    public string? Layout
    {
        get; set;
    }

    /// <summary>Main-axis packing for flex containers.
    /// <c>"start" | "center" | "end" | "space-between" | "space-around" | "space-evenly"</c>.</summary>
    public string? Justify
    {
        get; set;
    }

    // Note: cross-axis alignment for flex containers reuses the
    // Align field above (loader dispatches by widget type).

    /// <summary>Pixels between siblings inside a flex container.</summary>
    public float? Gap
    {
        get; set;
    }
    public float? GapRow
    {
        get; set;
    }
    public float? GapCol
    {
        get; set;
    }

    /// <summary>Padding inside a flex / grid container. Accepts a
    /// scalar (all sides) or a 4-element array (top, right, bottom,
    /// left) — the loader picks the right overload.</summary>
    public object? Padding
    {
        get; set;
    }

    // ── Grid-specific.
    /// <summary>Number of columns when <c>columnTemplates</c> is
    /// empty. Default 1.</summary>
    public int? Columns
    {
        get; set;
    }
    /// <summary>Per-column sizing (CSS grid-template-columns).
    /// Array of strings like <c>["100px","1fr","auto"]</c>.</summary>
    public string[]? ColumnTemplates
    {
        get; set;
    }
    public float? RowHeight
    {
        get; set;
    }

    // ── Child sizing hints ────────────────────────────────────

    /// <summary>Per-axis size string (see <see cref="Sizing.Parse"/>).
    /// Overrides the numeric Width/Height when present. Used by a
    /// flex / grid PARENT to decide this child's assigned size.</summary>
    public string? W
    {
        get; set;
    }
    public string? H
    {
        get; set;
    }
    /// <summary>Shorthand for both axes.</summary>
    public string? Size
    {
        get; set;
    }
    /// <summary>CSS flex-grow shorthand — same as writing
    /// <c>"w": "Nfr"</c>. Convenience because it reads better in
    /// button rows.</summary>
    public float? Flex
    {
        get; set;
    }

    /// <summary>Optional style-sheet classes (space-separated). Looked
    /// up in the runtime <see cref="UiStyleSheet"/> to fill in fields
    /// the node itself doesn't set. For styled nodes (Box, Text, ...) the
    /// classes are also matched against the Root's CSS rules at runtime.</summary>
    public string? Class
    {
        get; set;
    }

    // ── Styled-widget properties (Box, Text, Image, ResourceBar, ...) ──
    // Every key mirrors a CSS property; "css" takes raw declarations for anything else.

    /// <summary>Raw CSS declarations: <c>"padding: 8px; box-shadow: 0 4px 12px #000a"</c>.</summary>
    public string? Css
    {
        get; set;
    }
    /// <summary>"6" or "6 6 0 0" (tl tr br bl).</summary>
    public string? Radius
    {
        get; set;
    }
    public float? BorderWidth
    {
        get; set;
    }
    public string? BorderColor
    {
        get; set;
    }
    /// <summary>CSS box-shadow list.</summary>
    public string? Shadow
    {
        get; set;
    }
    /// <summary>Outer glow: <c>"14px #ffb84a80"</c> (blur [spread] colour).</summary>
    public string? Glow
    {
        get; set;
    }
    public string? InnerGlow
    {
        get; set;
    }
    public float? Opacity
    {
        get; set;
    }
    /// <summary>Font name registered with <see cref="Fonts"/> or a system family.</summary>
    public string? Font
    {
        get; set;
    }
    public float? FontSize
    {
        get; set;
    }
    /// <summary>"400", "700", "bold"...</summary>
    public string? FontWeight
    {
        get; set;
    }
    public float? LetterSpacing
    {
        get; set;
    }
    /// <summary>"uppercase" | "lowercase" | "capitalize".</summary>
    public string? TextTransform
    {
        get; set;
    }
    /// <summary>CSS text-shadow.</summary>
    public string? TextShadow
    {
        get; set;
    }
    /// <summary>"1.5px #000".</summary>
    public string? TextOutline
    {
        get; set;
    }
    /// <summary>Scalar or [v,h] / [t,r,b,l] like padding.</summary>
    public object? Margin
    {
        get; set;
    }
    public float? MinWidth
    {
        get; set;
    }
    public float? MaxWidth
    {
        get; set;
    }
    public float? MinHeight
    {
        get; set;
    }
    public float? MaxHeight
    {
        get; set;
    }
    /// <summary>Texture name (TextureManager) for a background image / icon.</summary>
    public string? Image
    {
        get; set;
    }
    /// <summary>"contain" | "cover" | "stretch" | "center" | "nine-slice".</summary>
    public string? ImageFit
    {
        get; set;
    }
    /// <summary>Nine-slice insets in source px: scalar or [t,r,b,l].</summary>
    public object? Slice
    {
        get; set;
    }
    public string? Tint
    {
        get; set;
    }
    /// <summary>CSS declarations applied while hovered.</summary>
    public string? Hover
    {
        get; set;
    }
    /// <summary>CSS declarations applied while pressed.</summary>
    public string? Pressed
    {
        get; set;
    }
    /// <summary>CSS declarations applied while disabled (JSON key <c>"disabledStyle"</c>).</summary>
    public string? DisabledStyle
    {
        get; set;
    }
    /// <summary>CSS declarations applied while selected (JSON key <c>"selectedStyle"</c>).</summary>
    public string? SelectedStyle
    {
        get; set;
    }
    /// <summary>Seconds visual properties ease between states.</summary>
    public float? Transition
    {
        get; set;
    }
    /// <summary>"top" | "middle" | "bottom".</summary>
    public string? VAlign
    {
        get; set;
    }
    public bool? Ellipsis
    {
        get; set;
    }
    public int? MaxLines
    {
        get; set;
    }
    /// <summary>Tooltip text (rich tags allowed).</summary>
    public string? Tooltip
    {
        get; set;
    }
    /// <summary>Event name for a right click (styled nodes).</summary>
    public string? OnRightClick
    {
        get; set;
    }
    /// <summary>Disabled (styled nodes ignore clicks and use their disabled style).</summary>
    public bool? Disabled
    {
        get; set;
    }
    public bool? Selected
    {
        get; set;
    }
    public bool? Focusable
    {
        get; set;
    }

    /// <summary>EquipmentSlot item kind ("weapon", "helm"...).</summary>
    public string? Kind
    {
        get; set;
    }

    // Widget-specific
    /// <summary>InventoryGrid rows / columns use <see cref="Columns"/> + this.</summary>
    public int? Rows
    {
        get; set;
    }
    public float? CellSize
    {
        get; set;
    }

    // Nested children.
    public List<UiNode>? Children
    {
        get; set;
    }
}
