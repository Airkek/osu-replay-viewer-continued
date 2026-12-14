using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using osuTK.Graphics.ES30;

namespace osu_replay_renderer_netcore.CustomHosts.Record;

internal sealed unsafe class VaapiRenderTargets : IDisposable
{
    private const uint drmPrime2 = 0x40000000;
    private const uint writeOnly = 2;
    private const uint separateLayers = 4;
    private const uint nv12 = 0x3231564e;
    private const uint r8 = 0x20203852;
    private const uint gr88 = 0x38385247;
    private const int eglLinuxDmaBuf = 0x3270;
    private const int eglSyncFence = 0x30f9;
    private const int eglConditionSatisfied = 0x30f6;
    private const int eglNone = 0x3038;
    private const int glTexture2D = 0x0de1;

    // VADRMPRIMESurfaceDescriptor from va_drmcommon.h
    [InlineArray(4)]
    private struct Four<T> where T : unmanaged
    {
        private T first;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Buffer
    {
        public int Fd;
        public uint Size;
        public ulong Modifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Layer
    {
        public uint Format, PlaneCount;
        public Four<uint> ObjectIndex, Offset, Pitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Surface
    {
        public uint Format, Width, Height, ObjectCount;
        public Four<Buffer> Objects;
        public uint LayerCount;
        public Four<Layer> Layers;
    }

    private sealed class Targets : IDisposable
    {
        public readonly int[] Textures = new int[2];
        public readonly int[] Framebuffers = new int[2];

        public void Dispose()
        {
            GL.DeleteFramebuffers(2, Framebuffers);
            GL.DeleteTextures(2, Textures);
        }
    }

    private readonly Dictionary<uint, Targets> cache = new();
    private nint display;
    private delegate* unmanaged<nint, nint, int, nint, int*, nint> createImage;
    private delegate* unmanaged<nint, nint, int> destroyImage;
    private delegate* unmanaged<int, nint, void> bindImage;

    private void Initialize()
    {
        display = eglGetCurrentDisplay();
        if (display == 0)
            throw new NotSupportedException("VA-API needs an EGL context. Use Wayland with Mesa or switch to Pipe");
        createImage = (delegate* unmanaged<nint, nint, int, nint, int*, nint>)eglGetProcAddress("eglCreateImageKHR");
        destroyImage = (delegate* unmanaged<nint, nint, int>)eglGetProcAddress("eglDestroyImageKHR");
        bindImage = (delegate* unmanaged<int, nint, void>)eglGetProcAddress("glEGLImageTargetTexture2DOES");
        if (createImage == null || destroyImage == null || bindImage == null)
            throw new NotSupportedException("Missing EGLImage support for VA-API");
    }

    public Fence Draw(nint vaDisplay, uint surfaceId, Size size, int sourceTexture, int program)
    {
        if (display == 0) Initialize();
        if (!cache.TryGetValue(surfaceId, out var targets))
            cache.Add(surfaceId, targets = Import(vaDisplay, surfaceId, size));

        GL.BindTexture(TextureTarget.Texture2D, sourceTexture);
        int plane = GL.GetUniformLocation(program, "uPlane");
        for (int i = 0; i < 2; i++)
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, targets.Framebuffers[i]);
            GL.Viewport(0, 0, size.Width >> i, size.Height >> i);
            GL.Uniform1(plane, i);
            GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        }

        nint sync = eglCreateSync(display, eglSyncFence, 0);
        if (sync == 0) throw EglError("Cannot create VA-API frame fence");
        GL.Flush();
        return new Fence(display, sync);
    }

    private Targets Import(nint vaDisplay, uint surfaceId, Size size)
    {
        int status = vaExportSurfaceHandle(vaDisplay, surfaceId, drmPrime2, writeOnly | separateLayers, out var surface);
        if (status != 0)
            throw new InvalidOperationException($"VA-API DMA-BUF export failed: {Marshal.PtrToStringUTF8(vaErrorStr(status))}");

        var targets = new Targets();
        try
        {
            if (surface.Format != nv12 || surface.LayerCount != 2 || surface.ObjectCount is 0 or > 4
                || surface.Width < size.Width || surface.Height < size.Height)
                throw new NotSupportedException("VA-API did not export a two-layer NV12 surface");

            GL.GenTextures(2, targets.Textures);
            GL.GenFramebuffers(2, targets.Framebuffers);
            for (int i = 0; i < 2; i++)
            {
                var layer = surface.Layers[i];
                if (layer.Format != (i == 0 ? r8 : gr88) || layer.PlaneCount != 1 || layer.ObjectIndex[0] >= surface.ObjectCount)
                    throw new NotSupportedException($"Unsupported VA-API plane {i} layout (DRM 0x{layer.Format:x})");

                ImportPlane(targets, i, layer, surface.Objects[(int)layer.ObjectIndex[0]], size);
            }
            return targets;
        }
        catch
        {
            targets.Dispose();
            throw;
        }
        finally
        {
            for (int i = 0; i < Math.Min(surface.ObjectCount, 4u); i++)
                close(surface.Objects[i].Fd);
        }
    }

    private void ImportPlane(Targets targets, int plane, Layer layer, Buffer buffer, Size size)
    {
        // Each plane has its own pitch and offset, even when sharing a single DMA-BUF
        int* attributes = stackalloc int[]
        {
            0x3057, size.Width >> plane, 0x3056, size.Height >> plane,
            0x3271, (int)layer.Format,
            0x3272, buffer.Fd, 0x3273, (int)layer.Offset[0], 0x3274, (int)layer.Pitch[0],
            0x3443, (int)buffer.Modifier, 0x3444, (int)(buffer.Modifier >> 32),
            eglNone
        };
        nint image = createImage(display, 0, eglLinuxDmaBuf, 0, attributes);
        if (image == 0) throw EglError($"Cannot import VA-API plane {plane} (modifier 0x{buffer.Modifier:x})");
        try
        {
            GL.BindTexture(TextureTarget.Texture2D, targets.Textures[plane]);
            bindImage(glTexture2D, image);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, targets.Framebuffers[plane]);
            GL.FramebufferTexture2D((All)FramebufferTarget.Framebuffer, (All)FramebufferAttachment.ColorAttachment0,
                (All)TextureTarget.Texture2D, targets.Textures[plane], 0);
            if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
                throw new NotSupportedException($"Cannot render into VA-API plane {plane}");
        }
        finally { destroyImage(display, image); }
    }

    public void Dispose()
    {
        foreach (var targets in cache.Values)
            targets.Dispose();
        cache.Clear();
    }

    internal readonly record struct Fence(nint Display, nint Sync) : IDisposable
    {
        public void Wait()
        {
            if (eglClientWaitSync(Display, Sync, 0, 5_000_000_000) != eglConditionSatisfied)
                throw EglError("Waiting for the VA-API frame fence failed or timed out");
        }

        public void Dispose()
        {
            if (Sync != 0) eglDestroySync(Display, Sync);
        }
    }

    private static VaapiException EglError(string message) => new($"{message} (EGL 0x{eglGetError():x})");

    [DllImport("libva.so.2")]
    private static extern int vaExportSurfaceHandle(nint display, uint surface, uint memoryType, uint flags, out Surface descriptor);
    [DllImport("libva.so.2")]
    private static extern nint vaErrorStr(int status);
    [DllImport("libc.so.6")]
    private static extern int close(int fd);
    [DllImport("libEGL.so.1")]
    private static extern nint eglGetCurrentDisplay();
    [DllImport("libEGL.so.1")]
    private static extern nint eglGetProcAddress(string name);
    [DllImport("libEGL.so.1")]
    private static extern nint eglCreateSync(nint display, int type, nint attributes);
    [DllImport("libEGL.so.1")]
    private static extern int eglClientWaitSync(nint display, nint sync, int flags, ulong timeout);
    [DllImport("libEGL.so.1")]
    private static extern int eglDestroySync(nint display, nint sync);
    [DllImport("libEGL.so.1")]
    private static extern int eglGetError();
}
