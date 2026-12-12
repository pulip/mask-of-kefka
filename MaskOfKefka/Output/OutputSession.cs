using System;
using Dalamud.Plugin.Services;
using MaskOfKefka.Capture;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace MaskOfKefka.Output;

/// <summary>
/// One output "session": the shared-frame bridge plus the window (with its own device and
/// event-driven render loop). On the game's render thread the only work is a single
/// CopyResource into a free ring slot (no Flush, no GetDesc, no VirtualQuery in steady state),
/// and zero work at all when the output window is minimized or backpressured.
/// </summary>
internal sealed unsafe class OutputSession : IDisposable
{
    private readonly SharedFrameBridge bridge = new();
    private readonly OutputWindowHost host;
    private uint frameCounter;
    private bool bridgeInitialized;
    private bool lastBorderless;
    private bool lastParkOffscreen;

    private OutputSession(nint adapterPtr, bool borderless, bool parkOffscreen)
    {
        host = new OutputWindowHost(bridge, adapterPtr);
        lastBorderless = borderless;
        lastParkOffscreen = parkOffscreen;
    }

    /// <summary>The user closed the window (or its thread died).</summary>
    public bool WindowClosed => host.Closed;

    public static OutputSession Start(IPluginLog log, Configuration config)
    {
        GameSources.InvalidateCache();

        var dev = GameSources.GameDevice;
        if (dev == null || dev->SwapChain == null || dev->D3D11Forwarder == null)
            throw new InvalidOperationException("Game device unavailable.");

        // The output device must live on the same adapter as the game's for resource sharing.
        var gameDevice = (ID3D11Device*)dev->D3D11Forwarder;
        IDXGIDevice* dxgiDevice = null;
        IDXGIAdapter* adapter = null;
        if (FAILED(gameDevice->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&dxgiDevice)))
            throw new InvalidOperationException("Could not query the game's DXGI device.");
        try
        {
            if (FAILED(dxgiDevice->GetAdapter(&adapter)))
                throw new InvalidOperationException("Could not get the game's DXGI adapter.");
        }
        finally
        {
            dxgiDevice->Release();
        }

        var session = new OutputSession((nint)adapter, config.Borderless, config.ParkOffscreen);
        session.host.Start((int)dev->SwapChain->Width, (int)dev->SwapChain->Height, config.Borderless, config.StartMinimized, config.ParkOffscreen);
        log.Information("Output window opened ({Width}x{Height}).", dev->SwapChain->Width, dev->SwapChain->Height);
        return session;
    }

    /// <summary>Minimizes the output window. OBS only; Discord cannot capture minimized
    /// windows - use Configuration.ParkOffscreen there.</summary>
    public void MinimizeWindow() => host.Minimize();

    public void RenderFrame(Configuration config)
    {
        if (host.Closed)
            return;

        // Always promote the previous frame's CopyResource (which was flushed by the game's
        // own Present()) even if this frame will be skipped by rate limiting or backpressure.
        bridge.PublishPending();

        if (host.Ready)
        {
            var wantBorderless = config.Borderless;
            if (wantBorderless != lastBorderless)
            {
                lastBorderless = wantBorderless;
                host.SetBorderless(wantBorderless);
            }

            var wantParked = config.ParkOffscreen;
            if (wantParked != lastParkOffscreen)
            {
                lastParkOffscreen = wantParked;
                host.SetParked(wantParked);
            }
        }

        // Rate limiter: skips the copy entirely to ease GPU load.
        frameCounter++;
        var interval = config.RenderEveryNthFrame;
        if (interval > 1 && frameCounter % (uint)interval != 0)
            return;

        // Skip touching game D3D11 objects completely when minimized or when consumer already
        // has fresh frames queued.
        if (!bridge.ShouldCopyFrame())
            return;

        var dev = GameSources.GameDevice;
        if (dev == null || dev->D3D11Forwarder == null || dev->D3D11DeviceContext == null)
            return;

        if (!bridgeInitialized)
        {
            bridge.Initialize((ID3D11Device*)dev->D3D11Forwarder);
            bridgeInitialized = true;
        }

        var context = (ID3D11DeviceContext*)dev->D3D11DeviceContext;

        if (!config.ShowGameUi && GameSources.TryGetRenderTarget(dev, config.RenderTargetIndex, out var sceneTex, out var sceneW, out var sceneH, out var sceneFmt))
        {
            bridge.CopyFrame(context, sceneTex, sceneW, sceneH, sceneFmt);
        }
        else if (GameSources.TryGetBackBuffer(dev, out var backBuffer, out var bbW, out var bbH, out var bbFmt))
        {
            // Default mode (and fallback when the "no UI" index is stale after a patch).
            bridge.CopyFrame(context, backBuffer, bbW, bbH, bbFmt);
        }
    }

    public void Dispose()
    {
        host.Dispose();
        bridge.Dispose();
        GameSources.InvalidateCache();
    }
}
