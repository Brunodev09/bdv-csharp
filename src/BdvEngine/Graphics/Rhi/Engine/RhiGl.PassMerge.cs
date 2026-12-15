namespace BdvEngine.Rhi;

// [dom-gpu] Render passes that survive a framebuffer switch, and clears inside a pass (WebGPU).
//
// GL code saves and restores the framebuffer binding around every offscreen draw (FullscreenPass.Draw, PassState, the DOM's
// layers, three's render targets): bind the target, clear, draw, bind back. RhiGl used to end the render pass at every
// bind, so N passes into one target were N render passes — N loads / stores of the target and, with a clear in each, N
// fully shaded draws. A GL driver records binds lazily and turns a clear after draws into a clear inside the pass; on a tile
// GPU (Apple) hidden-surface removal then shades only the last opaque draw of a pixel. Apple's GL and Chrome (ANGLE on
// Metal) both do: 12 opaque full-screen passes into one target cost what one costs, while RhiGl paid 12 (MOTHLIGHT's fx
// bench: 1.09 ms per render on WebGPU against 0.16 on GL; with distinct targets both cost 1.0 ms).
//
//  * Binding another framebuffer no longer ends the open pass: it is "detached" and ends at the next thing that needs the
//    encoder for something else — a draw or clear into another target (EnsurePass / Clear), a copy, blit, mip, readback,
//    query, submit (they all end the pass). Binding the pass's framebuffer back with nothing in between resumes it.
//  * A whole-target colour clear of the open pass's target after draws becomes a clear quad in that pass (the program
//    RhiMipmaps.ClearQuad already uses for scissored clears), not a new pass. Depth / stencil clears keep the load op.
//
// Ordering and results are unchanged: nothing can observe a target between two of its draws without ending the pass first.
// BDV_WEBGPU_PASSMERGE=0 restores the old behaviour (A/B).
public sealed partial class RhiGl
{
    /// <summary>[dom-gpu] Keep render passes open across framebuffer switches and clear inside them (default on;
    /// <c>BDV_WEBGPU_PASSMERGE=0</c> = a pass per bind, the old behaviour).</summary>
    public static bool PassMerge { get; set; } = Environment.GetEnvironmentVariable("BDV_WEBGPU_PASSMERGE") != "0";

    /// <summary>[dom-gpu] Clears recorded as a quad inside the open pass instead of starting a new pass (counter).</summary>
    public long MergedClears
    {
        get; private set;
    }
    /// <summary>[dom-gpu] Passes resumed after their framebuffer was bound again with nothing recorded in between (counter).</summary>
    public long ResumedPasses
    {
        get; private set;
    }

    private uint _passFbo;          // the framebuffer the open pass draws into
    private bool _passDetached;     // another framebuffer is bound: the open pass ends before anything else is recorded

    /// <summary>A framebuffer switch away from the open pass: keep the pass open (detached) when nothing is pending.</summary>
    private bool SwitchFramebufferLazily(uint name)
    {
        if (!PassMerge || _pass == null || _pendingColor || _pendingDepth || _pendingStencil)
            return false;
        if (name != _passFbo)
            _passDetached = true;   // (ResumePass attaches it again when its framebuffer comes back)
        return true;
    }

    /// <summary>The open pass's framebuffer is bound again: continue the pass when its attachments are the same.</summary>
    private void ResumePass()
    {
        if (!ReferenceEquals(DrawTarget(), _passTarget))
        {
            EndPass();
            return;
        }
        if (!_passDetached)
            return;
        ResumedPasses++;
        _passDetached = false;
        ApplyViewport();   // (state changed while detached is applied now)
        ApplyScissor();
    }

    /// <summary>Whether a whole-target clear goes into the open pass as a quad (colour only, after draws, same target).</summary>
    private bool MergeClearIntoPass(Target t, bool color, bool depth)
        => PassMerge && color && !depth && !_passDetached && _passDraws > 0 && ReferenceEquals(t, _passTarget) && !_pendingStencil;
}
