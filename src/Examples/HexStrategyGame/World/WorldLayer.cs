namespace HexStrategyGameApp;

/// <summary>
/// Which world layer a settlement or actor lives on. The simulation runs both
/// layers in lockstep on the same turn; entities can only interact with other
/// entities on the same layer unless they're stepping through a portal tile
/// (see WorldGenerator.PortalMask).
/// </summary>
public enum WorldLayer
{
    Surface,
    Underworld,
}
