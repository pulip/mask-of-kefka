using System;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace MaskOfKefka.Output;

/// <summary>
/// Hands frames from the game's D3D11 device to the output window's own device through
/// a lock-free 4-buffer ring of legacy shared textures — without calling context->Flush().
///
/// Why deferred publish replaces Flush():
///   UiBuilder.Draw runs inside the game's IDXGISwapChain::Present hook, right before
///   Dalamud draws ImGui and calls the real Present(). The game's own Present() submits
///   the immediate context to WDDM (just like Flush() does — submission, not GPU completion;
///   WDDM orders cross-device access to shared allocations once submitted). Recording
///   CopyResource as "pending" and publishing it on the next frame avoids an extra mid-frame
///   kernel Flush() while adding 1 frame of practical GPU headroom.
///
/// Why 4 slots are used without keyed mutexes:
///   At any moment up to 3 slots may be held off from producer reuse:
///     1. publishedIndex (newest published copy waiting for consumer)
///     2. consumerCurr   (slot currently being drawn by consumer)
///     3. consumerPrev   (slot from the previous Present, kept for 1 extra frame while the
///                        output GPU finishes it under SetMaximumFrameLatency(1))
///   With 4 slots, the producer always has a distinct slot to CopyResource into.
/// </summary>
internal sealed unsafe class SharedFrameBridge : IDisposable
{
    public const int BufferCount = 4;

    private ID3D11Device* device; // game device, not owned
    private readonly ID3D11Texture2D*[] textures = new ID3D11Texture2D*[BufferCount];
    private readonly nint[] handles = new nint[BufferCount];
    private D3D11_TEXTURE2D_DESC desc;

    // Source metadata cache to avoid per-frame COM GetDesc() calls in steady state.
    private ID3D11Texture2D* lastSource;
    private uint lastSourceWidth;
    private uint lastSourceHeight;
    private uint lastSourceFormat;

    // Producer-only state.
    private int pendingIndex = -1;
    private int recreateCooldown;
    private bool loggedNoFreeSlot;

    // Shared lock-free state.
    private int generation;
    private int publishedIndex = -1;
    private long publishedSeq;
    private long consumedSeq;
    private int consumerSlots; // packed: ((prev + 1) << 8) | (curr + 1); 0 means (-1, -1)
    private int consumerActive;
    private int consumerWaiting;
    private uint sourceWidth;
    private uint sourceHeight;

    // Auto-reset Win32 event signaled only when the consumer thread is asleep waiting for a frame.
    private HANDLE frameEvent;

    public SharedFrameBridge()
    {
        frameEvent = CreateEventW(null, BOOL.FALSE, BOOL.FALSE, null);
    }

    public nint FrameEventHandle => (nint)frameEvent.Value;

    public int Generation => Volatile.Read(ref generation);

    public long PublishedSequence => Volatile.Read(ref publishedSeq);

    public void Initialize(ID3D11Device* gameDevice) => device = gameDevice;

    public void SetConsumerActive(bool active)
    {
        Volatile.Write(ref consumerActive, active ? 1 : 0);
    }

    public void BeginWait()
    {
        Volatile.Write(ref consumerWaiting, 1);
        Thread.MemoryBarrier();
    }

    public void EndWait()
    {
        Volatile.Write(ref consumerWaiting, 0);
    }

    /// <summary>Consumer-side atomic seqlock snapshot of shared handles and source dimensions.</summary>
    public int Snapshot(nint[] dstHandles, out uint width, out uint height)
    {
        while (true)
        {
            var g1 = Volatile.Read(ref generation);
            if ((g1 & 1) != 0)
            {
                Thread.SpinWait(1);
                continue;
            }

            Thread.MemoryBarrier();
            for (var i = 0; i < BufferCount; i++)
                dstHandles[i] = Volatile.Read(ref handles[i]);
            width = Volatile.Read(ref sourceWidth);
            height = Volatile.Read(ref sourceHeight);
            Thread.MemoryBarrier();

            if (Volatile.Read(ref generation) == g1)
                return g1;
        }
    }

    /// <summary>
    /// Consumer-side lock-free acquire. Atomically protects the acquired slot (and preserves the
    /// previous slot for 1 extra frame in case the GPU is still finishing the prior Present)
    /// before returning it, guaranteeing the producer can never overwrite it.
    /// </summary>
    public int AcquireFrame(out long seq)
    {
        var prevPacked = Volatile.Read(ref consumerSlots);
        var oldCurr = (prevPacked & 0xFF) - 1;
        var oldPrev = ((prevPacked >> 8) & 0xFF) - 1;

        while (true)
        {
            var idx = Volatile.Read(ref publishedIndex);
            if (idx < 0)
            {
                seq = 0;
                return -1;
            }

            var nextPrev = idx != oldCurr ? oldCurr : oldPrev;
            var nextPacked = ((nextPrev + 1) << 8) | (idx + 1);
            Volatile.Write(ref consumerSlots, nextPacked);
            Thread.MemoryBarrier();

            seq = Volatile.Read(ref publishedSeq);
            if (Volatile.Read(ref publishedIndex) == idx)
            {
                Volatile.Write(ref consumedSeq, seq);
                return idx;
            }
        }
    }

    /// <summary>
    /// Promotes the previous frame's CopyResource (which was flushed to WDDM by the game's
    /// own Present()) to publishedIndex and wakes the consumer if it is sleeping.
    /// Cheap (~3ns, zero D3D calls) — call every frame even when skipping a copy.
    /// </summary>
    public void PublishPending()
    {
        if (pendingIndex < 0)
            return;

        Volatile.Write(ref publishedIndex, pendingIndex);
        pendingIndex = -1;
        Interlocked.Increment(ref publishedSeq); // full fence before checking consumerWaiting
        SignalConsumerIfWaiting();
    }

    /// <summary>
    /// Fast check before touching game D3D11 objects: skips copying completely when the
    /// output window is minimized or when the consumer already has fresh frames queued
    /// (e.g. game running at 240fps while output presents at 60Hz).
    /// </summary>
    public bool ShouldCopyFrame()
    {
        if (Volatile.Read(ref consumerActive) == 0)
            return false;

        var pub = Volatile.Read(ref publishedSeq);
        var con = Volatile.Read(ref consumedSeq);
        return pub - con < 2;
    }

    /// <summary>
    /// Copies the source into a guaranteed-free shared texture slot without calling Flush().
    /// The slot will be published on the next frame after the game's Present() submits it.
    /// </summary>
    public bool CopyFrame(ID3D11DeviceContext* context, ID3D11Texture2D* source, uint hintWidth, uint hintHeight, uint hintFormat)
    {
        if (device == null || source == null)
            return false;

        // Fast path: unchanged texture pointer and metadata -> skip COM source->GetDesc() call.
        var fastMatch = textures[0] != null &&
                        source == lastSource &&
                        hintWidth != 0 &&
                        hintHeight != 0 &&
                        hintWidth == lastSourceWidth &&
                        hintHeight == lastSourceHeight &&
                        hintFormat == lastSourceFormat;

        if (!fastMatch)
        {
            D3D11_TEXTURE2D_DESC srcDesc;
            source->GetDesc(&srcDesc);
            if (srcDesc.SampleDesc.Count != 1)
                return false; // shared textures cannot be MSAA

            if (textures[0] == null || srcDesc.Width != desc.Width || srcDesc.Height != desc.Height || srcDesc.Format != desc.Format)
            {
                if (recreateCooldown > 0)
                {
                    recreateCooldown--;
                    return false;
                }
                Recreate(&srcDesc);
                if (textures[0] == null)
                {
                    recreateCooldown = 300; // creation failed; do not retry (and spam the log) every frame
                    return false;
                }
            }

            lastSource = source;
            lastSourceWidth = hintWidth;
            lastSourceHeight = hintHeight;
            lastSourceFormat = hintFormat;
        }

        var pub = Volatile.Read(ref publishedIndex);
        var packed = Volatile.Read(ref consumerSlots);
        var curr = (packed & 0xFF) - 1;
        var prev = ((packed >> 8) & 0xFF) - 1;
        var writeSlot = PickFreeSlot(pub, curr, prev);
        if (writeSlot < 0)
        {
            if (!loggedNoFreeSlot)
            {
                loggedNoFreeSlot = true;
                Plugin.Log.Warning($"[bridge] no free slot available (pub={pub}, curr={curr}, prev={prev}, BufferCount={BufferCount}); skipping frame");
            }
            return false;
        }

        context->CopyResource((ID3D11Resource*)textures[writeSlot], (ID3D11Resource*)source);
        // No context->Flush()! The game's own IDXGISwapChain::Present() flushes the immediate
        // context immediately after UiBuilder.Draw returns; PublishPending() announces writeSlot
        // on the next frame.
        pendingIndex = writeSlot;
        return true;
    }

    public void Dispose()
    {
        ReleaseTextures();
        device = null;
        if (frameEvent != HANDLE.NULL)
        {
            _ = CloseHandle(frameEvent);
            frameEvent = HANDLE.NULL;
        }
    }

    private static int PickFreeSlot(int a, int b, int c)
    {
        for (var i = 0; i < BufferCount; i++)
        {
            if (i != a && i != b && i != c)
                return i;
        }
        return -1;
    }

    private void SignalConsumerIfWaiting()
    {
        if (Volatile.Read(ref consumerWaiting) != 0 &&
            Interlocked.Exchange(ref consumerWaiting, 0) != 0 &&
            frameEvent != HANDLE.NULL)
        {
            _ = SetEvent(frameEvent);
        }
    }

    private void Recreate(D3D11_TEXTURE2D_DESC* sourceDesc)
    {
        ReleaseTextures();

        var d = *sourceDesc;
        d.MipLevels = 1;
        d.ArraySize = 1;
        d.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        d.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);
        d.CPUAccessFlags = 0;
        d.MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED;

        var newHandles = new nint[BufferCount];
        for (var i = 0; i < BufferCount; i++)
        {
            if (!TryCreate(&d, ref textures[i], out newHandles[i]))
            {
                ReleaseTextures();
                Plugin.Log.Error("[bridge] shared texture ring creation failed; output stays blank");
                return;
            }
        }

        desc = d;
        // Seqlock write: odd generation while updating handles/dimensions, even when stable.
        Volatile.Write(ref generation, generation + 1);
        Thread.MemoryBarrier();
        for (var i = 0; i < BufferCount; i++)
            Volatile.Write(ref handles[i], newHandles[i]);
        Volatile.Write(ref sourceWidth, d.Width);
        Volatile.Write(ref sourceHeight, d.Height);
        Volatile.Write(ref publishedIndex, -1);
        Volatile.Write(ref publishedSeq, 0);
        Volatile.Write(ref consumedSeq, 0);
        Volatile.Write(ref consumerSlots, 0);
        pendingIndex = -1;
        Thread.MemoryBarrier();
        Volatile.Write(ref generation, generation + 1);
        SignalConsumerIfWaiting();
        Plugin.Log.Information($"[bridge] shared texture ring ({BufferCount}x) ready: {d.Width}x{d.Height} fmt={d.Format}");
    }

    private bool TryCreate(D3D11_TEXTURE2D_DESC* d, ref ID3D11Texture2D* texture, out nint handle)
    {
        handle = 0;

        fixed (ID3D11Texture2D** tex = &texture)
        {
            var hr = device->CreateTexture2D(d, null, tex);
            if (FAILED(hr))
            {
                Plugin.Log.Error($"[bridge] CreateTexture2D(shared) failed: 0x{(int)hr:X8}");
                texture = null;
                return false;
            }
        }

        IDXGIResource* resource = null;
        if (FAILED(texture->QueryInterface(__uuidof<IDXGIResource>(), (void**)&resource)))
        {
            Plugin.Log.Error("[bridge] QueryInterface IDXGIResource failed");
            return false;
        }
        HANDLE h = default;
        var hrHandle = resource->GetSharedHandle(&h);
        resource->Release();
        if (FAILED(hrHandle))
        {
            Plugin.Log.Error($"[bridge] GetSharedHandle failed: 0x{(int)hrHandle:X8}");
            return false;
        }

        handle = (nint)h.Value;
        return true;
    }

    private void ReleaseTextures()
    {
        Volatile.Write(ref generation, generation + 1);
        Thread.MemoryBarrier();

        for (var i = 0; i < BufferCount; i++)
        {
            if (textures[i] != null)
            {
                textures[i]->Release();
                textures[i] = null;
            }
            Volatile.Write(ref handles[i], 0);
        }

        Volatile.Write(ref sourceWidth, 0);
        Volatile.Write(ref sourceHeight, 0);
        Volatile.Write(ref publishedIndex, -1);
        Volatile.Write(ref publishedSeq, 0);
        Volatile.Write(ref consumedSeq, 0);
        Volatile.Write(ref consumerSlots, 0);
        pendingIndex = -1;
        lastSource = null;
        lastSourceWidth = 0;
        lastSourceHeight = 0;
        lastSourceFormat = 0;
        desc = default;

        Thread.MemoryBarrier();
        Volatile.Write(ref generation, generation + 1);
    }
}
