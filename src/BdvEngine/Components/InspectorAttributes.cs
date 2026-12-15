namespace BdvEngine;

// 2026-12-14 (engine refactor): the inspector's attributes live in the engine, not in BdvEngine.Editor — engine components
// and games put them on their fields whether or not the program ships the editor. They only describe; nothing here draws.

/// <summary>Give a numeric field a slider with real bounds instead of an unbounded drag:
/// <c>[Range(0, 10)] public float Speed = 3;</c>. Purely cosmetic — it changes the widget, never
/// the value's type or how it serialises.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class RangeAttribute : Attribute
{
    public readonly float Min, Max;
    public RangeAttribute(float min, float max)
    {
        Min = min;
        Max = max;
    }
}

/// <summary>Inspector tooltip for a field or property (the editor matches attributes by name, so a project's own
/// <c>[Tooltip]</c> / <c>[Description]</c> work too).</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class TooltipAttribute : Attribute
{
    public readonly string Text;
    public TooltipAttribute(string text) => Text = text;
}

/// <summary>Start a titled group of rows in the inspector at this member (Unity's <c>[Header]</c>; <c>[ExportCategory]</c>,
/// <c>[ExportGroup]</c> and <c>[Category]</c> do the same).</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class HeaderAttribute : Attribute
{
    public readonly string Title;
    public HeaderAttribute(string title) => Title = title;
}

/// <summary>Hide a public field or property from the inspector (it still serialises).</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class HideInInspectorAttribute : Attribute
{
}
