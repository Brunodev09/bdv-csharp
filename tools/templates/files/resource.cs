using BdvEngine;

namespace __NS__;

/// <summary>TODO: what this data describes. One .res.json file per variant: { "type": "__CLASS__", ... }.</summary>
public sealed class __CLASS__ : Resource
{
    [Export(Min = 0, Max = 100)] public int Value = 1;
    [Export] public string Label = "";
}
