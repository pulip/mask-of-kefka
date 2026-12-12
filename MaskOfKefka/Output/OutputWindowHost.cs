using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace MaskOfKefka.Output;

/// <summary>
/// The output window plus everything that presents to it: its own single-threaded D3D11
/// device, swapchain and event-driven render loop, all on a low-priority dedicated thread.
/// Frames arrive from the game through the SharedFrameBridge. The thread sleeps in the OS
/// kernel between frames (0% CPU, 0% GPU, 0 redundant DWM compositions) and stops all work
/// completely when minimized.
/// </summary>
internal sealed unsafe class OutputWindowHost : IDisposable
{
    private const string WindowClassName = "MaskOfKefkaOutput";
    private const string WindowTitle = "Mask of Kefka";

    /// <summary>Custom message: reapplies the window style (bordered/borderless) on the owning thread.</summary>
    private const uint WmApplyStyle = WM.WM_APP + 1;

    /// <summary>Custom message: parks/restores the window position on the owning thread.</summary>
    private const uint WmApplyPlacement = WM.WM_APP + 2;

    /// <summary>Pixels of the parked window left inside the virtual screen. Enough to keep
    /// the window "visible" for capture-source enumeration and DWM composition (minimized
    /// windows are neither), small enough to be out of sight.</summary>
    private const int ParkedStripSize = 8;

    private const uint BorderedStyle = WS.WS_OVERLAPPEDWINDOW;
    private const uint BorderlessStyle = WS.WS_POPUP | WS.WS_THICKFRAME | WS.WS_MINIMIZEBOX | WS.WS_MAXIMIZEBOX;

    // Fullscreen triangle generated from SV_VertexID (no vertex buffer, no input layout).
    // Alpha is forced to 1 so the OBS/Discord WGC capture does not come out translucent.
    // psmain_copy uses integer texel Load() when output matches source resolution (1:1),
    // avoiding bilinear filtering overhead (1 texel fetch instead of 4).
    private const string ShaderSource = """
        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        VSOut vsmain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
            o.uv = uv;
            return o;
        }

        Texture2D tex0 : register(t0);
        SamplerState samp0 : register(s0);

        float4 psmain_copy(VSOut i) : SV_Target
        {
            return float4(tex0.Load(int3((int2)i.pos.xy, 0)).rgb, 1.0);
        }

        float4 psmain_scale(VSOut i) : SV_Target
        {
            return float4(tex0.Sample(samp0, i.uv).rgb, 1.0);
        }
        """;

    // WndProc is static (native callback); since there is only one window per plugin,
    // the state it needs lives in statics.
    private static volatile bool borderless;
    private static volatile bool parkOffscreen;
    private static volatile bool parked;
    private static RECT savedNormalRect;
    private static bool hasSavedNormalRect;
    private static volatile uint clientWidth;
    private static volatile uint clientHeight;
    private static volatile bool needsRepaint;

    private readonly SharedFrameBridge bridge;
    private readonly nint adapterPtr; // IDXGIAdapter*, ref owned by us, released by the thread
    private readonly nint[] snapshotHandles = new nint[SharedFrameBridge.BufferCount];

    private Thread? thread;
    private nint hwnd;
    private volatile bool ready;
    private volatile bool closed;
    private volatile bool stopRequested;
    private int adapterReleased;
    private bool startMinimized;
    private bool startParked;

    // Everything below is owned exclusively by the window thread.
    private ID3D11Device* device;
    private ID3D11DeviceContext* context;
    private IDXGISwapChain1* swapChain;
    private ID3D11RenderTargetView* rtv;
    private ID3D11VertexShader* vertexShader;
    private ID3D11PixelShader* pixelShaderCopy;
    private ID3D11PixelShader* pixelShaderScale;
    private ID3D11SamplerState* sampler;
    private readonly ID3D11Texture2D*[] frameTextures = new ID3D11Texture2D*[SharedFrameBridge.BufferCount];
    private readonly ID3D11ShaderResourceView*[] frameSrvs = new ID3D11ShaderResourceView*[SharedFrameBridge.BufferCount];
    private uint swapWidth;
    private uint swapHeight;
    private uint srcWidth;
    private uint srcHeight;
    private bool usingCopyShader;
    private int seenGeneration;
    private long lastRenderedSeq;

    public OutputWindowHost(SharedFrameBridge bridge, nint adapterPtr)
    {
        this.bridge = bridge;
        this.adapterPtr = adapterPtr;
    }

    public HWND Hwnd => (HWND)(void*)hwnd;

    /// <summary>Window created and presenting.</summary>
    public bool Ready => ready;

    /// <summary>Window was closed (by the user or an error) and its thread ended.</summary>
    public bool Closed => closed;

    public void Start(int initialClientWidth, int initialClientHeight, bool startBorderless, bool startMinimized, bool startParked)
    {
        if (thread != null)
            throw new InvalidOperationException("Output window already started.");

        borderless = startBorderless;
        parkOffscreen = startParked;
        parked = false;
        hasSavedNormalRect = false;
        clientWidth = 0;
        clientHeight = 0;
        needsRepaint = true;
        stopRequested = false;
        this.startMinimized = startMinimized;
        this.startParked = startParked;
        thread = new Thread(() => ThreadMain(initialClientWidth, initialClientHeight))
        {
            IsBackground = true,
            Name = "MaskOfKefka.OutputWindow",
            Priority = ThreadPriority.BelowNormal,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public void Dispose()
    {
        stopRequested = true;
        Thread.MemoryBarrier();
        var h = Volatile.Read(ref hwnd);
        if (h != 0)
            PostMessageW((HWND)(void*)h, WM.WM_CLOSE, 0u, 0);
        if (thread != null)
            thread.Join(3000);
        else
            ReleaseAdapter();
        closed = true;
    }

    /// <summary>Minimizes the output window. OBS-only: Discord cannot capture minimized
    /// windows (use <see cref="SetParked"/> instead). Safe to call from any thread.</summary>
    public void Minimize()
    {
        if (ready && hwnd != 0)
            PostMessageW((HWND)(void*)hwnd, WM.WM_SYSCOMMAND, SC.SC_MINIMIZE, 0);
    }

    /// <summary>Discord mode: parks the window mostly off-screen (or restores it) at runtime.
    /// Safe to call from any thread.</summary>
    public void SetParked(bool value)
    {
        if (parkOffscreen == value)
            return;
        parkOffscreen = value;
        if (ready && hwnd != 0)
            PostMessageW((HWND)(void*)hwnd, WmApplyPlacement, 0u, 0);
    }

    /// <summary>Toggles bordered/borderless at runtime. Safe to call from any thread.</summary>
    public void SetBorderless(bool value)
    {
        if (borderless == value)
            return;
        borderless = value;
        if (ready && hwnd != 0)
            PostMessageW((HWND)(void*)hwnd, WmApplyStyle, 0u, 0);
    }

    /// <summary>Top-left corner that parks the window so only a strip of
    /// <see cref="ParkedStripSize"/> pixels remains inside the virtual screen (bottom-right);
    /// the rest extends off-screen from here.</summary>
    private static (int x, int y) ParkedPosition()
    {
        var vx = GetSystemMetrics(SM.SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM.SM_YVIRTUALSCREEN);
        var vw = GetSystemMetrics(SM.SM_CXVIRTUALSCREEN);
        var vh = GetSystemMetrics(SM.SM_CYVIRTUALSCREEN);
        return (vx + vw - ParkedStripSize, vy + vh - ParkedStripSize);
    }

    private void ThreadMain(int initialClientWidth, int initialClientHeight)
    {
        try
        {
            RunWindow(initialClientWidth, initialClientHeight);
        }
        finally
        {
            bridge.SetConsumerActive(false);
            ReleaseAdapter();
            ready = false;
            closed = true;
            Volatile.Write(ref hwnd, 0);
        }
    }

    private void RunWindow(int initialClientWidth, int initialClientHeight)
    {
        fixed (char* clsName = WindowClassName)
        fixed (char* title = WindowTitle)
        {
            var hInstance = (HINSTANCE)(void*)GetModuleHandleW(null);

            // A registration may have survived a previous plugin reload; removal failing is fine.
            _ = UnregisterClassW(clsName, hInstance);

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = CS.CS_HREDRAW | CS.CS_VREDRAW,
                lpfnWndProc = &WndProc,
                hInstance = hInstance,
                hCursor = LoadCursorW(HINSTANCE.NULL, IDC.IDC_ARROW),
                lpszClassName = clsName,
            };
            if (RegisterClassExW(&wc) == 0)
                return;

            try
            {
                var style = borderless ? BorderlessStyle : BorderedStyle;
                var rect = new RECT { right = initialClientWidth, bottom = initialClientHeight };
                _ = AdjustWindowRectEx(&rect, style, BOOL.FALSE, 0);

                // Discord mode: create the window mostly off-screen (8px strip on the virtual
                // screen) instead of minimized. Minimized windows are missing from capture
                // pickers and stop updating; a mostly-off-screen visible window is captured
                // whole by WGC-based capture (OBS, Discord) at full resolution.
                var createX = CW_USEDEFAULT;
                var createY = CW_USEDEFAULT;
                if (startParked && !startMinimized)
                {
                    (createX, createY) = ParkedPosition();
                    parked = true;
                }

                var window = CreateWindowExW(
                    0,
                    clsName,
                    title,
                    style,
                    createX,
                    createY,
                    rect.right - rect.left,
                    rect.bottom - rect.top,
                    HWND.NULL,
                    HMENU.NULL,
                    hInstance,
                    null);
                if (window == HWND.NULL)
                    return;

                Volatile.Write(ref hwnd, (nint)window.Value);
                Thread.MemoryBarrier();
                if (stopRequested)
                {
                    _ = DestroyWindow(window);
                    return;
                }

                // Without stealing focus from the game. Minimized is only viable for OBS on
                // current Windows 11; Discord cannot capture minimized windows (see
                // Configuration.ParkOffscreen).
                _ = ShowWindow(window, startMinimized ? SW.SW_SHOWMINNOACTIVE : SW.SW_SHOWNOACTIVATE);

                RECT initialRect;
                if (GetClientRect(window, &initialRect))
                {
                    clientWidth = (uint)Math.Max(0, initialRect.right - initialRect.left);
                    clientHeight = (uint)Math.Max(0, initialRect.bottom - initialRect.top);
                }

                try
                {
                    InitD3D(window);
                    if (stopRequested)
                    {
                        _ = DestroyWindow(window);
                        return;
                    }
                    Plugin.Log.Information("[output] window device and swapchain ready");
                    ready = true;
                    MainLoop(window);
                }
                catch (Exception e)
                {
                    Plugin.Log.Error(e, "[output] window thread failed");
                }
                finally
                {
                    bridge.SetConsumerActive(false);
                    ReleaseD3D();
                }
            }
            finally
            {
                _ = UnregisterClassW(clsName, hInstance);
            }
        }
    }

    private void MainLoop(HWND window)
    {
        MSG msg;
        var eventHandle = (HANDLE)(void*)bridge.FrameEventHandle;

        while (true)
        {
            if (stopRequested)
            {
                _ = DestroyWindow(window);
                return;
            }

            while (PeekMessageW(&msg, HWND.NULL, 0, 0, PM.PM_REMOVE))
            {
                if (msg.message == WM.WM_QUIT)
                    return;
                _ = TranslateMessage(&msg);
                _ = DispatchMessageW(&msg);
            }

            var width = clientWidth;
            var height = clientHeight;
            if (width == 0 || height == 0)
            {
                // Window is minimized: stop both producer copies and consumer wakeups completely.
                bridge.SetConsumerActive(false);
                _ = WaitMessage();
                continue;
            }

            bridge.SetConsumerActive(true);

            if (rtv == null || width != swapWidth || height != swapHeight)
            {
                ResizeSwapChain(width, height);
                needsRepaint = true;
            }

            var currentGen = bridge.Generation;
            if (currentGen != seenGeneration)
            {
                SyncSharedTextures();
                needsRepaint = true;
            }

            var publishedSeq = bridge.PublishedSequence;
            if (publishedSeq > 0 && (publishedSeq != lastRenderedSeq || needsRepaint))
            {
                var slot = bridge.AcquireFrame(out var acquiredSeq);
                if (slot >= 0 && bridge.Generation == seenGeneration)
                {
                    needsRepaint = false;
                    lastRenderedSeq = acquiredSeq;
                    var srvLocal = frameSrvs[slot];
                    if (srvLocal != null)
                    {
                        var renderTarget = rtv;
                        context->OMSetRenderTargets(1, &renderTarget, null);
                        context->PSSetShaderResources(0, 1, &srvLocal);
                        context->Draw(3, 0);

                        // Vsync paces output to at most the monitor refresh rate.
                        var hr = swapChain->Present(1, 0);
                        if (hr == DXGI.DXGI_ERROR_DEVICE_REMOVED || hr == DXGI.DXGI_ERROR_DEVICE_RESET)
                            ThrowIfFailed(hr, "Present (output)");
                        continue;
                    }
                }
            }
            else if (publishedSeq == 0)
            {
                // Nothing published yet (e.g. startup or Recreate failure cooldown); clear
                // any WM_PAINT flag so it does not keep waking the loop until a frame arrives.
                needsRepaint = false;
            }

            // Event-driven sleep: zero CPU/GPU/DWM work until a new game frame or Win32 message arrives.
            bridge.BeginWait();
            var recheckSeq = bridge.PublishedSequence;
            var hasWork = stopRequested ||
                          (recheckSeq > 0 && (recheckSeq != lastRenderedSeq || needsRepaint)) ||
                          bridge.Generation != seenGeneration ||
                          clientWidth != width ||
                          clientHeight != height;
            if (!hasWork)
            {
                if (eventHandle != HANDLE.NULL)
                    _ = MsgWaitForMultipleObjectsEx(1, &eventHandle, 500, QS.QS_ALLINPUT, MWMO.MWMO_INPUTAVAILABLE);
                else
                    Thread.Sleep(16);
            }
            bridge.EndWait();
        }
    }

    private void SyncSharedTextures()
    {
        var generation = bridge.Snapshot(snapshotHandles, out var newSrcW, out var newSrcH);
        ReleaseFrameTextures();
        srcWidth = newSrcW;
        srcHeight = newSrcH;

        var allValid = true;
        for (var i = 0; i < SharedFrameBridge.BufferCount; i++)
        {
            if (snapshotHandles[i] == 0)
            {
                allValid = false;
                break;
            }
        }

        if (allValid)
        {
            for (var i = 0; i < SharedFrameBridge.BufferCount; i++)
                OpenFrameTexture(snapshotHandles[i], ref frameTextures[i], ref frameSrvs[i]);
        }

        seenGeneration = generation;
        lastRenderedSeq = 0;
        UpdatePixelShader();
    }

    private void UpdatePixelShader()
    {
        if (context == null || pixelShaderCopy == null || pixelShaderScale == null)
            return;

        var wantCopy = swapWidth != 0 && swapHeight != 0 && swapWidth == srcWidth && swapHeight == srcHeight;
        if (wantCopy == usingCopyShader)
            return;

        usingCopyShader = wantCopy;
        context->PSSetShader(wantCopy ? pixelShaderCopy : pixelShaderScale, null, 0);
    }

    private void InitD3D(HWND window)
    {
        var adapter = (IDXGIAdapter*)adapterPtr;

        var levels = stackalloc D3D_FEATURE_LEVEL[2] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        fixed (ID3D11Device** dev = &device)
        fixed (ID3D11DeviceContext** ctx = &context)
        {
            ThrowIfFailed(
                D3D11CreateDevice(
                    adapter,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN,
                    HMODULE.NULL,
                    (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_SINGLETHREADED,
                    levels,
                    2,
                    D3D11.D3D11_SDK_VERSION,
                    dev,
                    null,
                    ctx),
                "D3D11CreateDevice (output)");
        }

        // Best-effort: keep output device at lowest GPU scheduling priority so FFXIV always
        // wins GPU time, and cap frame latency to 1 so in-flight GPU work never piles up.
        IDXGIDevice1* dxgiDevice1 = null;
        if (SUCCEEDED(device->QueryInterface(__uuidof<IDXGIDevice1>(), (void**)&dxgiDevice1)))
        {
            _ = dxgiDevice1->SetMaximumFrameLatency(1);
            _ = dxgiDevice1->SetGPUThreadPriority(-7);
            dxgiDevice1->Release();
        }

        CompileShaders();
        CreateSampler();

        // Bind static pipeline state once instead of every frame.
        context->IASetInputLayout(null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vertexShader, null, 0);
        context->PSSetShader(pixelShaderScale, null, 0);
        usingCopyShader = false;
        var samplerLocal = sampler;
        context->PSSetSamplers(0, 1, &samplerLocal);

        IDXGIFactory2* factory = null;
        ThrowIfFailed(adapter->GetParent(__uuidof<IDXGIFactory2>(), (void**)&factory), "GetParent IDXGIFactory2");
        try
        {
            var desc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = 0,
                Height = 0,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                BufferUsage = DXGI.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_DISCARD,
                Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_IGNORE,
            };
            fixed (IDXGISwapChain1** sc = &swapChain)
                ThrowIfFailed(factory->CreateSwapChainForHwnd((IUnknown*)device, window, &desc, null, null, sc), "CreateSwapChainForHwnd (output)");

            // Alt+Enter on the output window must not attempt exclusive fullscreen.
            _ = factory->MakeWindowAssociation(window, DXGI.DXGI_MWA_NO_ALT_ENTER);
        }
        finally
        {
            factory->Release();
        }
    }

    private void ReleaseD3D()
    {
        ReleaseFrameTextures();
        Release(ref rtv);
        Release(ref swapChain);
        Release(ref sampler);
        Release(ref pixelShaderCopy);
        Release(ref pixelShaderScale);
        Release(ref vertexShader);
        Release(ref context);
        Release(ref device);
        ReleaseAdapter();
    }

    private void ReleaseAdapter()
    {
        if (adapterPtr != 0 && Interlocked.Exchange(ref adapterReleased, 1) == 0)
            ((IDXGIAdapter*)adapterPtr)->Release();
    }

    private void OpenFrameTexture(nint handle, ref ID3D11Texture2D* texture, ref ID3D11ShaderResourceView* srv)
    {
        fixed (ID3D11Texture2D** tex = &texture)
        {
            var hr = device->OpenSharedResource((HANDLE)(void*)handle, __uuidof<ID3D11Texture2D>(), (void**)tex);
            if (FAILED(hr))
            {
                Plugin.Log.Error($"[output] OpenSharedResource failed: 0x{(int)hr:X8} (handle=0x{handle:X})");
                texture = null;
                return;
            }
        }
        fixed (ID3D11ShaderResourceView** view = &srv)
        {
            var hr = device->CreateShaderResourceView((ID3D11Resource*)texture, null, view);
            if (FAILED(hr))
            {
                Plugin.Log.Error($"[output] CreateShaderResourceView failed: 0x{(int)hr:X8}");
                Release(ref texture);
                return;
            }
        }
    }

    private void ReleaseFrameTextures()
    {
        if (context != null)
        {
            ID3D11ShaderResourceView* nullSrv = null;
            context->PSSetShaderResources(0, 1, &nullSrv);
        }

        for (var i = 0; i < SharedFrameBridge.BufferCount; i++)
        {
            Release(ref frameSrvs[i]);
            Release(ref frameTextures[i]);
        }
    }

    private void ResizeSwapChain(uint width, uint height)
    {
        Release(ref rtv);
        ThrowIfFailed(swapChain->ResizeBuffers(0, width, height, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0), "ResizeBuffers (output)");

        ID3D11Texture2D* backBuffer = null;
        ThrowIfFailed(swapChain->GetBuffer(0, __uuidof<ID3D11Texture2D>(), (void**)&backBuffer), "GetBuffer (output)");
        try
        {
            fixed (ID3D11RenderTargetView** view = &rtv)
                ThrowIfFailed(device->CreateRenderTargetView((ID3D11Resource*)backBuffer, null, view), "CreateRenderTargetView (output)");
        }
        finally
        {
            backBuffer->Release();
        }

        swapWidth = width;
        swapHeight = height;

        var viewport = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1.0f };
        context->RSSetViewports(1, &viewport);
        UpdatePixelShader();
    }

    private void CompileShaders()
    {
        var vsBlob = CompileShader("vsmain", "vs_5_0");
        try
        {
            fixed (ID3D11VertexShader** vs = &vertexShader)
                ThrowIfFailed(device->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), null, vs), "CreateVertexShader");
        }
        finally
        {
            vsBlob->Release();
        }

        var psCopyBlob = CompileShader("psmain_copy", "ps_5_0");
        try
        {
            fixed (ID3D11PixelShader** ps = &pixelShaderCopy)
                ThrowIfFailed(device->CreatePixelShader(psCopyBlob->GetBufferPointer(), psCopyBlob->GetBufferSize(), null, ps), "CreatePixelShader (copy)");
        }
        finally
        {
            psCopyBlob->Release();
        }

        var psScaleBlob = CompileShader("psmain_scale", "ps_5_0");
        try
        {
            fixed (ID3D11PixelShader** ps = &pixelShaderScale)
                ThrowIfFailed(device->CreatePixelShader(psScaleBlob->GetBufferPointer(), psScaleBlob->GetBufferSize(), null, ps), "CreatePixelShader (scale)");
        }
        finally
        {
            psScaleBlob->Release();
        }
    }

    private static ID3DBlob* CompileShader(string entryPoint, string target)
    {
        var source = Encoding.ASCII.GetBytes(ShaderSource);
        var entryBytes = Encoding.ASCII.GetBytes(entryPoint + "\0");
        var targetBytes = Encoding.ASCII.GetBytes(target + "\0");

        ID3DBlob* code = null;
        ID3DBlob* errors = null;
        fixed (byte* pSource = source)
        fixed (byte* pEntry = entryBytes)
        fixed (byte* pTarget = targetBytes)
        {
            var hr = D3DCompile(pSource, (nuint)source.Length, null, null, null, (sbyte*)pEntry, (sbyte*)pTarget, 0, 0, &code, &errors);
            if (FAILED(hr))
            {
                var message = errors != null ? Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer()) : "no details";
                if (errors != null)
                    errors->Release();
                throw new InvalidOperationException($"D3DCompile({entryPoint}) failed: 0x{(int)hr:X8}, {message}");
            }

            if (errors != null)
                errors->Release();
            return code;
        }
    }

    private void CreateSampler()
    {
        var desc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
            MaxLOD = float.MaxValue,
        };
        fixed (ID3D11SamplerState** s = &sampler)
            ThrowIfFailed(device->CreateSamplerState(&desc, s), "CreateSamplerState");
    }

    private static void Release<T>(ref T* comObject) where T : unmanaged
    {
        if (comObject != null)
        {
            ((IUnknown*)comObject)->Release();
            comObject = null;
        }
    }

    private static void ThrowIfFailed(HRESULT hr, string what)
    {
        if (FAILED(hr))
            throw new InvalidOperationException($"{what} failed: 0x{(int)hr:X8}");
    }

    [UnmanagedCallersOnly]
    private static LRESULT WndProc(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case WM.WM_DESTROY:
                PostQuitMessage(0);
                return 0;

            // No background: the swapchain covers the whole client area; avoids resize flicker.
            case WM.WM_ERASEBKGND:
                return 1;

            case WM.WM_PAINT:
                _ = ValidateRect(window, null);
                needsRepaint = true;
                return 0;

            case WM.WM_SIZE:
            {
                if ((nuint)wParam.Value == 1) // SIZE_MINIMIZED
                {
                    clientWidth = 0;
                    clientHeight = 0;
                }
                else
                {
                    var lp = (nuint)lParam.Value;
                    clientWidth = (uint)(lp & 0xFFFF);
                    clientHeight = (uint)((lp >> 16) & 0xFFFF);
                    needsRepaint = true;
                }
                return 0;
            }

            case WmApplyStyle:
            {
                var style = (borderless ? BorderlessStyle : BorderedStyle) | WS.WS_VISIBLE;
                _ = SetWindowLongPtrW(window, GWL.GWL_STYLE, (nint)style);
                // SWP_FRAMECHANGED forces Windows to recompute the frame with the new style.
                _ = SetWindowPos(window, HWND.NULL, 0, 0, 0, 0,
                    SWP.SWP_NOMOVE | SWP.SWP_NOSIZE | SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE | SWP.SWP_FRAMECHANGED);
                return 0;
            }

            case WmApplyPlacement:
            {
                // Never move a minimized window: parking is meaningless there and
                // SetWindowPos could restore it unexpectedly. (Start-minimized + Discord
                // mode is a contradictory config; minimized wins.)
                if (IsIconic(window))
                    return 0;

                if (parkOffscreen && !parked)
                {
                    RECT currentRect;
                    if (GetWindowRect(window, &currentRect))
                    {
                        savedNormalRect = currentRect;
                        hasSavedNormalRect = true;
                    }

                    var (px, py) = ParkedPosition();
                    _ = SetWindowPos(window, HWND.NULL, px, py, 0, 0,
                        SWP.SWP_NOSIZE | SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);
                    parked = true;
                }
                else if (!parkOffscreen && parked)
                {
                    if (hasSavedNormalRect)
                    {
                        // Clamp into the virtual screen in case monitors changed meanwhile.
                        var vx = GetSystemMetrics(SM.SM_XVIRTUALSCREEN);
                        var vy = GetSystemMetrics(SM.SM_YVIRTUALSCREEN);
                        var vw = GetSystemMetrics(SM.SM_CXVIRTUALSCREEN);
                        var vh = GetSystemMetrics(SM.SM_CYVIRTUALSCREEN);
                        var rx = Math.Clamp(savedNormalRect.left, vx, vx + vw - ParkedStripSize);
                        var ry = Math.Clamp(savedNormalRect.top, vy, vy + vh - ParkedStripSize);
                        _ = SetWindowPos(window, HWND.NULL, rx, ry, 0, 0,
                            SWP.SWP_NOSIZE | SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);
                    }

                    parked = false;
                }

                return 0;
            }

            // Borderless has no title bar: the window body becomes the drag handle and an
            // 8px strip along the edges becomes the resize handle.
            case WM.WM_NCHITTEST when borderless:
            {
                var x = (int)(short)((nuint)lParam.Value & 0xFFFF);
                var y = (int)(short)(((nuint)lParam.Value >> 16) & 0xFFFF);
                RECT rect;
                if (!GetWindowRect(window, &rect))
                    break;

                const int grip = 8;
                var left = x < rect.left + grip;
                var right = x >= rect.right - grip;
                var top = y < rect.top + grip;
                var bottom = y >= rect.bottom - grip;

                if (top && left) return HTTOPLEFT;
                if (top && right) return HTTOPRIGHT;
                if (bottom && left) return HTBOTTOMLEFT;
                if (bottom && right) return HTBOTTOMRIGHT;
                if (left) return HTLEFT;
                if (right) return HTRIGHT;
                if (top) return HTTOP;
                if (bottom) return HTBOTTOM;
                return HTCAPTION;
            }
        }

        return DefWindowProcW(window, message, wParam, lParam);
    }
}
