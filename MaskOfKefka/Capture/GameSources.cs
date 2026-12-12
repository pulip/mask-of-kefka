using System.Runtime.InteropServices;

using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TerraFX.Interop.DirectX;

namespace MaskOfKefka.Capture;

/// <summary>
/// Access to the game's textures via FFXIVClientStructs. Everything here is patch-sensitive:
/// see .dev/UPDATING.md before touching it.
/// </summary>
internal static unsafe class GameSources
{
    /// <summary>
    /// Offset where the Texture* pointer table starts inside RenderTargetManager
    /// (right after the vtable/header, at the _gBuffers field). Verify it in
    /// FFXIVClientStructs/FFXIV/Client/Graphics/Render/RenderTargetManager.cs after each patch.
    /// </summary>
    internal const int RenderTargetTableOffset = 0x20;

    /// <summary>
    /// Not every slot in the table is a texture pointer; the tail of the struct holds
    /// resolution fields and flags. The scan validates each pointer before dereferencing,
    /// but the range stays within the struct size.
    /// </summary>
    internal static int RenderTargetSlotCount => (sizeof(RenderTargetManager) - RenderTargetTableOffset) / 8;

    internal static Device* GameDevice => Device.Instance();

    // Cached render-target validation state (game render thread only).
    // Avoids calling VirtualQuery (kernel syscall) twice every frame when the slot pointer is unchanged.
    private static RenderTargetManager* cachedRtm;
    private static int cachedIndex = -1;
    private static Texture* cachedTexObj;
    private static ID3D11Texture2D* cachedD3DTex;
    private static uint cachedSwapWidth;
    private static uint cachedSwapHeight;
    private static uint cachedTexWidth;
    private static uint cachedTexHeight;
    private static uint cachedTexFormat;
    private static int cachedRejectedIndex = -1;
    private static Texture* cachedRejectedTexObj;

    internal static void InvalidateCache()
    {
        cachedRtm = null;
        cachedIndex = -1;
        cachedTexObj = null;
        cachedD3DTex = null;
        cachedSwapWidth = 0;
        cachedSwapHeight = 0;
        cachedTexWidth = 0;
        cachedTexHeight = 0;
        cachedTexFormat = 0;
        cachedRejectedIndex = -1;
        cachedRejectedTexObj = null;
    }

    /// <summary>Game backbuffer: scene + game UI, still without ImGui/Dalamud.</summary>
    internal static bool TryGetBackBuffer(Device* dev, out ID3D11Texture2D* texture, out uint width, out uint height, out uint format)
    {
        texture = null;
        width = 0;
        height = 0;
        format = 0;

        if (dev == null || dev->SwapChain == null)
            return false;

        var bb = dev->SwapChain->BackBuffer;
        if (bb == null || !LooksLikePointer(bb->D3D11Texture2D))
            return false;

        texture = (ID3D11Texture2D*)bb->D3D11Texture2D;
        width = bb->ActualWidth;
        height = bb->ActualHeight;
        format = (uint)bb->TextureFormat;
        return true;
    }

    /// <summary>Arbitrary game render target ("no UI" mode).</summary>
    internal static bool TryGetRenderTarget(Device* dev, int index, out ID3D11Texture2D* texture, out uint width, out uint height, out uint format)
    {
        texture = null;
        width = 0;
        height = 0;
        format = 0;

        if (index < 0 || index >= RenderTargetSlotCount)
            return false;

        var rtm = RenderTargetManager.Instance();
        if (rtm == null)
            return false;

        var swapW = dev != null && dev->SwapChain != null ? dev->SwapChain->Width : 0u;
        var swapH = dev != null && dev->SwapChain != null ? dev->SwapChain->Height : 0u;

        var slots = (Texture**)((byte*)rtm + RenderTargetTableOffset);
        var t = slots[index];

        // Fast path: same validated slot pointer and unchanged metadata at the same swapchain
        // resolution -> 0 VirtualQuery syscalls. Checking the scalar fields too catches dynamic
        // resolution changes (e.g. DRS/FSR/DLSS) that alter ActualWidth/Height in place.
        if (rtm == cachedRtm &&
            index == cachedIndex &&
            t == cachedTexObj &&
            t != null &&
            swapW == cachedSwapWidth &&
            swapH == cachedSwapHeight &&
            (ID3D11Texture2D*)t->D3D11Texture2D == cachedD3DTex &&
            t->ActualWidth == cachedTexWidth &&
            t->ActualHeight == cachedTexHeight &&
            (uint)t->TextureFormat == cachedTexFormat)
        {
            texture = cachedD3DTex;
            width = cachedTexWidth;
            height = cachedTexHeight;
            format = cachedTexFormat;
            return true;
        }

        // Fast reject for an unchanged invalid slot (e.g. scalar field at a bad user index).
        if (rtm == cachedRtm &&
            index == cachedRejectedIndex &&
            t == cachedRejectedTexObj &&
            swapW == cachedSwapWidth &&
            swapH == cachedSwapHeight)
        {
            return false;
        }

        if (!IsPlausibleTexture(t) || t->ActualWidth == 0 || t->ActualWidth > 16384 || t->ActualHeight == 0 || t->ActualHeight > 16384)
        {
            cachedRtm = rtm;
            cachedRejectedIndex = index;
            cachedRejectedTexObj = t;
            cachedSwapWidth = swapW;
            cachedSwapHeight = swapH;
            cachedTexObj = null;
            cachedD3DTex = null;
            return false;
        }

        var d3dTex = (ID3D11Texture2D*)t->D3D11Texture2D;
        var texW = t->ActualWidth;
        var texH = t->ActualHeight;
        var texFmt = (uint)t->TextureFormat;

        cachedRtm = rtm;
        cachedIndex = index;
        cachedTexObj = t;
        cachedD3DTex = d3dTex;
        cachedSwapWidth = swapW;
        cachedSwapHeight = swapH;
        cachedTexWidth = texW;
        cachedTexHeight = texH;
        cachedTexFormat = texFmt;
        cachedRejectedIndex = -1;
        cachedRejectedTexObj = null;

        texture = d3dTex;
        width = texW;
        height = texH;
        format = texFmt;
        return true;
    }

    /// <summary>Maintenance tool: lists the plausible slots to the log to find the scene index.</summary>
    internal static void DumpRenderTargets(IPluginLog log)
    {
        var rtm = RenderTargetManager.Instance();
        if (rtm == null)
        {
            log.Warning("RenderTargetManager unavailable.");
            return;
        }

        log.Information($"RenderTargetManager @ {(nuint)rtm:X}, {RenderTargetSlotCount} slots starting at +0x{RenderTargetTableOffset:X}:");
        var slots = (Texture**)((byte*)rtm + RenderTargetTableOffset);
        for (var i = 0; i < RenderTargetSlotCount; i++)
        {
            var t = slots[i];
            if (!IsPlausibleTexture(t))
                continue;
            if (t->ActualWidth == 0 || t->ActualWidth > 16384 || t->ActualHeight == 0 || t->ActualHeight > 16384)
                continue;

            log.Information($"  [{i,3}] {t->ActualWidth}x{t->ActualHeight} fmt={t->TextureFormat} srv={(t->D3D11ShaderResourceView != null ? "yes" : "no")}");
        }
    }

    /// <summary>
    /// The table mixes pointers with scalar fields (ints, flags). Before dereferencing,
    /// require a canonical, 8-aligned user-space address to avoid access violations.
    /// This alone is not sufficient: scalar pairs (e.g. two resolution uints) and function
    /// pointers form canonical aligned values too. Such false positives crashed the game in
    /// DumpRenderTargets, so candidates must also pass IsReadableRange below.
    /// </summary>
    private static bool LooksLikePointer(void* p)
        => p != null && ((nuint)p & 0x7) == 0 && (nuint)p > 0x10000 && (nuint)p < 0x7FFF_FFFF_0000;

    // Fields we dereference end at D3D11ShaderResourceView (+0x70, 8 bytes).
    private const int TextureFieldsSize = 0x78;

    private static bool IsPlausibleTexture(Texture* t)
    {
        if (!LooksLikePointer(t) || !IsReadableRange(t, (nuint)TextureFieldsSize))
            return false;

        var tex = t->D3D11Texture2D;
        return LooksLikePointer(tex) && IsReadableRange(tex, (nuint)sizeof(nuint));
    }

    /// <summary>
    /// True only if the whole range lies in a single committed, readable, non-executable
    /// region. Executable pages are rejected so code pointers (e.g. RenderSizeCallback in
    /// the table tail) can never pass; Texture objects live on the heap.
    /// </summary>
    private static bool IsReadableRange(void* p, nuint size)
    {
        if (p == null || size == 0)
            return false;

        var addr = (nuint)p;
        if (addr + size < addr)
            return false;

        if (VirtualQuery(p, out var mbi, (nuint)sizeof(MemoryBasicInformation)) == 0)
            return false;

        const uint MEM_COMMIT = 0x1000;
        const uint PAGE_GUARD = 0x100;
        if (mbi.State != MEM_COMMIT || (mbi.Protect & PAGE_GUARD) != 0)
            return false;

        // PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY (low byte, modifiers masked out).
        if ((mbi.Protect & 0xFF) is not (0x02 or 0x04 or 0x08))
            return false;

        var regionEnd = (nuint)mbi.BaseAddress + mbi.RegionSize;
        return addr + size <= regionEnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public void* BaseAddress;
        public void* AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQuery(
        void* address,
        out MemoryBasicInformation buffer,
        nuint length);
}
