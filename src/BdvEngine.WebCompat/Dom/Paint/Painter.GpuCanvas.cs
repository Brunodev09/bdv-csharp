using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Dom.Paint;

// [dom-gpu] Canvases whose pixels are a GPU texture — a GPU canvas (HTMLCanvasElement.getGpuContext, Dom/Core/GpuCanvas.cs)
// or a WebGL renderer's window canvas (BdvEngine.Web.WebApp) — painted as their texture, like Chrome's composited canvas
// layer: no readback, no upload, the texture sampled where the canvas sits in paint order.
internal static partial class Painter
{
    /// <summary>The texture of a surface canvas in its content box: object-fit / object-position and border-radius like an image;
    /// premultiplied (rgb + below × (1 − a)); 1:1 on whole device pixels → exact texel copies, scaled → bilinear (Chrome's
    /// canvas scaling), <c>image-rendering: pixelated / crisp-edges</c> → nearest. An opaque canvas (WebGL <c>alpha: false</c>)
    /// covers what is under it: the texture over black, which is its colour with alpha 1. Repainted when the texture is
    /// reallocated or replaced (the placeholder canvas' version); its content changes need no repaint (the texture is
    /// sampled every frame; cached layers holding it follow its content stamp).</summary>
    private static void PaintSurface(LayoutBox b, HTMLCanvasElement ce, ICanvasSurface surface, (float x, float y, float w, float h) content)
    {
        _liveCanvases[b] = (ce._canvas, ce._canvas.ContentVersion);
        var tex = surface.SurfaceTexture(ce.width, ce.height, out float u1, out float v1);
        if (tex == null)
            return;
        var cs = b.Style;
        // object-fit against the intrinsic size (the drawing buffer's, in CSS px)
        float iw = Math.Max(1, ce.width) * _dpr, ih = Math.Max(1, ce.height) * _dpr;
        float dw = content.w, dh = content.h;
        switch (cs.ObjectFit)
        {
            case ObjectFit.Contain:
                {
                    float s = MathF.Min(content.w / iw, content.h / ih);
                    dw = iw * s;
                    dh = ih * s;
                    break;
                }
            case ObjectFit.Cover:
                {
                    float s = MathF.Max(content.w / iw, content.h / ih);
                    dw = iw * s;
                    dh = ih * s;
                    break;
                }
            case ObjectFit.None:
                dw = iw;
                dh = ih;
                break;
            case ObjectFit.ScaleDown:
                {
                    float s = MathF.Min(1, MathF.Min(content.w / iw, content.h / ih));
                    dw = iw * s;
                    dh = ih * s;
                    break;
                }
        }
        float dx = content.x + cs.ObjectPositionX.Resolve((content.w - dw) / _dpr) * _dpr;
        float dy = content.y + cs.ObjectPositionY.Resolve((content.h - dh) / _dpr) * _dpr;
        if (cs.ObjectFit != ObjectFit.Fill)
        {
            dx = R(dx);
            dy = R(dy);
        }
        float fx0 = MathF.Max(content.x, dx), fy0 = MathF.Max(content.y, dy);
        float fx1 = MathF.Min(content.x + content.w, dx + dw), fy1 = MathF.Min(content.y + content.h, dy + dh);
        if (fx1 <= fx0 || fy1 <= fy0)
            return;
        bool round = cs.HasBorderRadius;
        Radii4 radii = default;
        if (round)
        {
            fx0 = content.x;
            fy0 = content.y;
            fx1 = content.x + content.w;
            fy1 = content.y + content.h;
            radii = Inset(Radii(b, b.W, b.H), (b.BorderT + b.PadT) * _dpr, (b.BorderR + b.PadR) * _dpr, (b.BorderB + b.PadB) * _dpr, (b.BorderL + b.PadL) * _dpr);
        }
        if (surface.Opaque)
        {
            // alpha: false — black under the picture (rgb + black × (1 − a) = rgb, alpha 1); the letterbox stays transparent
            float ox0 = MathF.Max(fx0, dx), oy0 = MathF.Max(fy0, dy), ox1 = MathF.Min(fx1, dx + dw), oy1 = MathF.Min(fy1, dy + dh);
            ref var o = ref Inst(b, DomGpu.KFill, DomGpu.FSolid, ox0, oy0, ox1 - ox0, oy1 - oy0);
            if (round)
                SetRadii(ref o, radii);
            o.C0 = 0xFF000000u;   // opaque black (Pack: a << 24 | b << 16 | g << 8 | r)
        }
        // texels land on device pixels one to one: a unit-scale, axis-aligned layer and a drawn size equal to the texture's
        var m = b.PL;
        bool exact = MathF.Abs(dw - tex.Width * u1) < 0.01f && MathF.Abs(dh - tex.Height * v1) < 0.01f
            && m.B == 0 && m.C == 0 && MathF.Abs(m.A - 1) < 1e-4f && MathF.Abs(m.D - 1) < 1e-4f;
        int flags = DomGpu.FImage;
        if (exact || cs.ImageRendering is ImageRendering.Pixelated or ImageRendering.CrispEdges)
            flags |= DomGpu.FNearest;
        ref var si = ref Inst(b, DomGpu.KFill, flags, fx0, fy0, fx1 - fx0, fy1 - fy0, tex: tex);
        if (round)
            SetRadii(ref si, radii);
        si.P0 = dx;
        si.P1 = dy;
        si.P2 = dw;
        si.P3 = dh;
        if (surface.TopDown)
        {
            si.Q0 = 0;
            si.Q1 = 0;
            si.Q2 = u1;
            si.Q3 = v1;
        }
        else
        {
            si.Q0 = 0;
            si.Q1 = v1;
            si.Q2 = u1;
            si.Q3 = 0;
        }   // GL rows: the top of the picture is v1
    }
}
