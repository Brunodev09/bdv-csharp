using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>macOS: bind the editor host's shared IOSurface as this context's render target texture (zero-copy present;
/// see tools/Live/SharedSurface.cs). Anything else: not available, the host reads frames back instead.</summary>
internal static class SharedSurfaceGl
{
    private const string OGL = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
    [DllImport(OGL)] private static extern IntPtr CGLGetCurrentContext();
    [DllImport(OGL)] private static extern int CGLTexImageIOSurface2D(IntPtr ctx, uint target, uint internalFormat, int width, int height, uint format, uint type, IntPtr ioSurface, uint plane);

    private const uint TextureRectangle = 0x84F5, Rgba8 = 0x8058, Bgra = 0x80E1, UInt8888Rev = 0x8367;

    /// <summary>Attach <paramref name="surface"/> as COLOR0 of the bound framebuffer. False when unsupported or it failed.</summary>
    public static bool Bind(GL gl, IntPtr surface, int w, int h, out uint texture)
    {
        texture = 0;
        if (!OperatingSystem.IsMacOS() || surface == IntPtr.Zero)
            return false;
        try
        {
            texture = gl.GenTexture();
            gl.BindTexture((TextureTarget)TextureRectangle, texture);
            int err = CGLTexImageIOSurface2D(CGLGetCurrentContext(), TextureRectangle, Rgba8, w, h, Bgra, UInt8888Rev, surface, 0);
            gl.BindTexture((TextureTarget)TextureRectangle, 0);
            if (err != 0)
            {
                gl.DeleteTexture(texture);
                texture = 0;
                Console.Error.WriteLine($"[editor] IOSurface bind failed (CGL {err})");
                return false;
            }
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, (TextureTarget)TextureRectangle, texture, 0);
            return true;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[editor] IOSurface unavailable: {e.Message}");
            if (texture != 0)
                gl.DeleteTexture(texture);
            texture = 0;
            return false;
        }
    }
}
