using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace iPrtSc.Recording;

/// <summary>
/// The glue between Direct3D 11 (Vortice) and the WinRT capture/media APIs: WinRT speaks
/// IDirect3DDevice / IDirect3DSurface, the GPU work (cropping a frame) speaks ID3D11*.
/// Plain COM calls through the documented interop entry points, no extra packages.
/// </summary>
internal static unsafe class D3DInterop
{
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr graphicsSurface);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    /// <summary>A hardware D3D11 device with BGRA support, safe to use from several threads.</summary>
    public static ID3D11Device CreateDevice()
    {
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out ID3D11Device? device)
             .CheckError();
        // Capture frames arrive on a pool thread while the encoder pulls on its own: the
        // immediate context must serialize itself.
        using (var mt = device!.QueryInterface<ID3D11Multithread>())
            mt.SetMultithreadProtected(true);
        return device;
    }

    /// <summary>Wraps a D3D11 device as the WinRT IDirect3DDevice the capture API takes.</summary>
    public static IDirect3DDevice CreateWinRTDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var ptr));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    /// <summary>Wraps a texture as the WinRT IDirect3DSurface a media sample takes.</summary>
    public static IDirect3DSurface CreateWinRTSurface(ID3D11Texture2D texture)
    {
        using var dxgi = texture.QueryInterface<IDXGISurface>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11SurfaceFromDXGISurface(dxgi.NativePointer, out var ptr));
        try { return MarshalInterface<IDirect3DSurface>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    /// <summary>The D3D11 texture behind a captured frame's surface (caller disposes it).</summary>
    public static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        IntPtr abi = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var iid = IID_IDirect3DDxgiInterfaceAccess;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(abi, ref iid, out var access));
            try
            {
                // IDirect3DDxgiInterfaceAccess::GetInterface is the first method after IUnknown.
                var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)access)[3];
                Guid texIid = typeof(ID3D11Texture2D).GUID;
                IntPtr tex;
                Marshal.ThrowExceptionForHR(getInterface(access, &texIid, &tex));
                return new ID3D11Texture2D(tex);
            }
            finally { Marshal.Release(access); }
        }
        finally { MarshalInterface<IDirect3DSurface>.DisposeAbi(abi); }
    }

    /// <summary>A capture item for one monitor (HMONITOR).</summary>
    public static GraphicsCaptureItem CreateItemForMonitor(IntPtr hmonitor)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(cls, cls.Length, out var hstr));
        try
        {
            var iid = IID_IGraphicsCaptureItemInterop;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstr, ref iid, out var factory));
            try
            {
                // IGraphicsCaptureItemInterop: CreateForWindow (3), CreateForMonitor (4).
                var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)factory)[4];
                Guid itemIid = IID_IGraphicsCaptureItem;
                IntPtr item;
                Marshal.ThrowExceptionForHR(createForMonitor(factory, hmonitor, &itemIid, &item));
                try { return GraphicsCaptureItem.FromAbi(item); }
                finally { Marshal.Release(item); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(hstr); }
    }
}
