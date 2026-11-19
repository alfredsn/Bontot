using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Bontot
{
    // ======================================================================================================
    // Native plumbing for the screen recorder: Direct3D 11 (GPU frames and colour conversion), Media
    // Foundation (hardware encoder, MP4 writer) and WASAPI (system sound, microphone). Windows APIs only.
    //
    // D3D11 and Media Foundation objects are kept as raw COM pointers and called through their vtables.
    // That keeps the per-frame path free of runtime callable wrappers: no apartment marshalling, no release
    // on the finalizer thread, and a texture goes back to its pool the moment the code lets go of it.
    // Slot numbers are the method order in the Windows SDK headers (d3d11.h, mfobjects.h, mfreadwrite.h).
    // ======================================================================================================

    /// <summary>A failed Windows call: the HRESULT and what the recorder was doing.</summary>
    internal sealed class RecException : Exception
    {
        public readonly int Hr;
        public RecException(int hr, string what) : base(what + " (0x" + hr.ToString("X8") + ")") { Hr = hr; }
    }

    /// <summary>The delegate for one vtable slot. Every object of a class shares its vtable, so a delegate is made
    /// once per function and reused.</summary>
    internal static class Vt<T> where T : class
    {
        static readonly Dictionary<IntPtr, T> cache = new Dictionary<IntPtr, T>();

        public static T At(IntPtr obj, int slot)
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            T d;
            lock (cache)
            {
                if (!cache.TryGetValue(fn, out d))
                {
                    d = (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
                    cache[fn] = d;
                }
            }
            return d;
        }
    }

    internal static unsafe class Com
    {
        public const int S_OK = 0, E_ACCESSDENIED = unchecked((int)0x80070005), E_NOINTERFACE = unchecked((int)0x80004002);

        public static void Check(int hr, string what) { if (hr < 0) throw new RecException(hr, what); }

        public static void Release(ref IntPtr p)
        {
            IntPtr x = p;
            p = IntPtr.Zero;
            if (x != IntPtr.Zero) Marshal.Release(x);
        }

        /// <summary>QueryInterface; IntPtr.Zero when the object doesn't have the interface.</summary>
        public static IntPtr Query(IntPtr p, Guid iid)
        {
            IntPtr r;
            return p != IntPtr.Zero && Marshal.QueryInterface(p, ref iid, out r) >= 0 ? r : IntPtr.Zero;
        }

        // ---- delegate shapes (first argument = the object) ----
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int Fn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Vn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnI(IntPtr self, int a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnU(IntPtr self, uint a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnL(IntPtr self, long a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnP(IntPtr self, IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnOutP(IntPtr self, out IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnOutU(IntPtr self, out uint a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnOutL(IntPtr self, out long a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnOutG(IntPtr self, out Guid a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPU(IntPtr self, IntPtr a, uint b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUP(IntPtr self, uint a, IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUL(IntPtr self, uint a, long b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUI(IntPtr self, uint a, int b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUOutP(IntPtr self, uint a, out IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPOutU(IntPtr self, IntPtr a, out uint b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPOutP(IntPtr self, void* a, out IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUPP(IntPtr self, uint a, IntPtr b, IntPtr c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUUOutP(IntPtr self, uint a, uint b, out IntPtr c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPUOutP(IntPtr self, IntPtr a, uint b, out IntPtr c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPPOutP(IntPtr self, void* a, void* b, out IntPtr c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPPPOutP(IntPtr self, IntPtr a, IntPtr b, void* c, out IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUUPP(IntPtr self, uint a, uint b, IntPtr c, IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnUUOutGOutP(IntPtr self, uint a, uint b, out Guid c, out IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGU(IntPtr self, ref Guid key, uint v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGQ(IntPtr self, ref Guid key, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGG(IntPtr self, ref Guid key, ref Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGP(IntPtr self, ref Guid key, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGOutU(IntPtr self, ref Guid key, out uint v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGOutQ(IntPtr self, ref Guid key, out ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGOutG(IntPtr self, ref Guid key, out Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGOutP(IntPtr self, ref Guid key, out IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGOutPOutU(IntPtr self, ref Guid key, out IntPtr v, out uint n);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnLock(IntPtr self, out IntPtr data, out uint max, out uint cur);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnRead(IntPtr self, uint stream, uint control, out uint actual, out uint flags, out long time, out IntPtr sample);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnBlt(IntPtr self, IntPtr vp, IntPtr view, uint frame, uint count, void* streams);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnCopyRegion(IntPtr self, IntPtr dst, uint dstSub, uint x, uint y, uint z, IntPtr src, uint srcSub, void* box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnP(IntPtr self, void* a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPP(IntPtr self, IntPtr a, void* b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPIP(IntPtr self, IntPtr a, int b, void* c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPUI(IntPtr self, IntPtr a, uint b, int c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPUP(IntPtr self, IntPtr a, uint b, void* c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPUIP(IntPtr self, IntPtr a, uint b, int c, void* d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPUIIP(IntPtr self, IntPtr a, uint b, int c, int d, void* e);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnIOutU(IntPtr self, int a, out uint b);
    }

    #region Direct3D 11

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public uint SampleCount, SampleQuality;
        public int Usage;
        public uint BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct D3D11_BOX { public uint left, top, front, right, bottom, back; }
    [StructLayout(LayoutKind.Sequential)] internal struct DXGI_RATIONAL { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_VIDEO_PROCESSOR_CONTENT_DESC
    {
        public int InputFrameFormat;
        public DXGI_RATIONAL InputFrameRate;
        public uint InputWidth, InputHeight;
        public DXGI_RATIONAL OutputFrameRate;
        public uint OutputWidth, OutputHeight;
        public int Usage;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct D3D11_VP_INPUT_VIEW_DESC { public uint FourCC; public int ViewDimension; public uint MipSlice, ArraySlice; }
    [StructLayout(LayoutKind.Sequential)] internal struct D3D11_VP_OUTPUT_VIEW_DESC { public int ViewDimension; public uint MipSlice, FirstArraySlice, ArraySize; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_VIDEO_PROCESSOR_STREAM
    {
        public int Enable;
        public uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
        public IntPtr PastSurfaces, InputSurface, FutureSurfaces, PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct D3D11_VIDEO_COLOR { public float A, B, C, D; }

    internal static unsafe class D3D
    {
        public const int DriverHardware = 1, DriverWarp = 5;
        public const uint CreateBgraSupport = 0x20, CreateVideoSupport = 0x800, SdkVersion = 7;
        public const int FormatBgra8 = 87, FormatNv12 = 103;
        public const uint BindShaderResource = 0x8, BindRenderTarget = 0x20;
        public const int DeviceRemoved = unchecked((int)0x887A0005), DeviceReset = unchecked((int)0x887A0007), DeviceHung = unchecked((int)0x887A0006);

        public static readonly Guid IidTexture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
        public static readonly Guid IidVideoDevice = new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
        public static readonly Guid IidVideoContext = new Guid("61F21C45-3C0E-4A74-9CEA-67100D9AD5E4");
        public static readonly Guid IidMultithread = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0");
        public static readonly Guid IidDxgiDevice = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

        [DllImport("d3d11.dll")]
        public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, [In] int[] levels, uint levelCount,
            uint sdk, out IntPtr device, out int level, out IntPtr context);

        /// <summary>The Windows Runtime wrapper (IDirect3DDevice) the capture API wants around a DXGI device.</summary>
        [DllImport("d3d11.dll")]
        public static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        // ID3D11Device
        public static int CreateTexture2D(IntPtr dev, ref D3D11_TEXTURE2D_DESC desc, out IntPtr tex)
        {
            fixed (D3D11_TEXTURE2D_DESC* p = &desc) return Vt<Com.FnPPOutP>.At(dev, 5)(dev, p, null, out tex);
        }
        public static int RemovedReason(IntPtr dev) { return Vt<Com.Fn>.At(dev, 39)(dev); }

        // ID3D10Multithread
        public static void SetMultithreadProtected(IntPtr mt) { Vt<Com.FnI>.At(mt, 5)(mt, 1); }
        // IDXGIDevice
        public static void SetGpuThreadPriority(IntPtr dxgi, int priority) { Vt<Com.FnI>.At(dxgi, 10)(dxgi, priority); }

        // ID3D11DeviceContext
        public static void CopyRegion(IntPtr ctx, IntPtr dst, uint dstSub, IntPtr src, uint srcSub, uint w, uint h)
        {
            D3D11_BOX box;
            box.left = 0; box.top = 0; box.front = 0; box.right = w; box.bottom = h; box.back = 1;
            Vt<Com.VnCopyRegion>.At(ctx, 46)(ctx, dst, dstSub, 0, 0, 0, src, srcSub, &box);
        }
        public static void Flush(IntPtr ctx) { Vt<Com.Vn>.At(ctx, 111)(ctx); }

        // ID3D11Texture2D
        public static D3D11_TEXTURE2D_DESC Describe(IntPtr tex)
        {
            D3D11_TEXTURE2D_DESC d;
            Vt<Com.VnP>.At(tex, 10)(tex, &d);
            return d;
        }

        // ID3D11VideoDevice
        public static int CreateEnumerator(IntPtr vd, ref D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc, out IntPtr en)
        {
            fixed (D3D11_VIDEO_PROCESSOR_CONTENT_DESC* p = &desc) return Vt<Com.FnPOutP>.At(vd, 10)(vd, p, out en);
        }
        public static int CreateProcessor(IntPtr vd, IntPtr en, out IntPtr vp) { return Vt<Com.FnPUOutP>.At(vd, 4)(vd, en, 0, out vp); }
        public static int CreateInputView(IntPtr vd, IntPtr tex, IntPtr en, out IntPtr view)
        {
            D3D11_VP_INPUT_VIEW_DESC d;
            d.FourCC = 0; d.ViewDimension = 1; d.MipSlice = 0; d.ArraySlice = 0;   // TEXTURE2D
            return Vt<Com.FnPPPOutP>.At(vd, 8)(vd, tex, en, &d, out view);
        }
        public static int CreateOutputView(IntPtr vd, IntPtr tex, IntPtr en, uint slice, bool array, out IntPtr view)
        {
            D3D11_VP_OUTPUT_VIEW_DESC d;
            d.ViewDimension = array ? 2 : 1; d.MipSlice = 0; d.FirstArraySlice = slice; d.ArraySize = 1;
            return Vt<Com.FnPPPOutP>.At(vd, 9)(vd, tex, en, &d, out view);
        }
        // ID3D11VideoProcessorEnumerator: bit 0 = usable as input, bit 1 = usable as output
        public static uint FormatSupport(IntPtr en, int format)
        {
            uint flags;
            return Vt<Com.FnIOutU>.At(en, 8)(en, format, out flags) >= 0 ? flags : 0;
        }

        // ID3D11VideoContext
        public static void VpOutputRect(IntPtr vc, IntPtr vp, RECT r) { Vt<Com.VnPIP>.At(vc, 13)(vc, vp, 1, &r); }
        public static void VpBackground(IntPtr vc, IntPtr vp, bool yCbCr, D3D11_VIDEO_COLOR c) { Vt<Com.VnPIP>.At(vc, 14)(vc, vp, yCbCr ? 1 : 0, &c); }
        public static void VpOutputColorSpace(IntPtr vc, IntPtr vp, uint cs) { Vt<Com.VnPP>.At(vc, 15)(vc, vp, &cs); }
        public static void VpStreamFormat(IntPtr vc, IntPtr vp, int frameFormat) { Vt<Com.VnPUI>.At(vc, 27)(vc, vp, 0, frameFormat); }
        public static void VpStreamColorSpace(IntPtr vc, IntPtr vp, uint cs) { Vt<Com.VnPUP>.At(vc, 28)(vc, vp, 0, &cs); }
        public static void VpStreamRate(IntPtr vc, IntPtr vp) { Vt<Com.VnPUIIP>.At(vc, 29)(vc, vp, 0, 0, 0, null); }   // NORMAL, no repeat
        public static void VpSourceRect(IntPtr vc, IntPtr vp, RECT r) { Vt<Com.VnPUIP>.At(vc, 30)(vc, vp, 0, 1, &r); }
        public static void VpDestRect(IntPtr vc, IntPtr vp, RECT r) { Vt<Com.VnPUIP>.At(vc, 31)(vc, vp, 0, 1, &r); }
        public static void VpAutoProcessing(IntPtr vc, IntPtr vp, bool on) { Vt<Com.VnPUI>.At(vc, 37)(vc, vp, 0, on ? 1 : 0); }
        public static int VpBlt(IntPtr vc, IntPtr vp, IntPtr outView, IntPtr inView)
        {
            D3D11_VIDEO_PROCESSOR_STREAM s = new D3D11_VIDEO_PROCESSOR_STREAM();
            s.Enable = 1;
            s.InputSurface = inView;
            return Vt<Com.FnBlt>.At(vc, 53)(vc, vp, outView, 0, 1, &s);
        }
    }

    #endregion

    #region Media Foundation

    [StructLayout(LayoutKind.Sequential)]
    internal struct MF_SINK_WRITER_STATISTICS
    {
        public uint cb;
        public long LastTimestampReceived, LastTimestampEncoded, LastTimestampProcessed, LastStreamTickReceived, LastSinkSampleRequest;
        public ulong NumSamplesReceived, NumSamplesEncoded, NumSamplesProcessed, NumStreamTicksReceived;
        public uint ByteCountQueued;
        public ulong ByteCountProcessed;
        public uint NumOutstandingSinkSampleRequests, AverageSampleRateReceived, AverageSampleRateEncoded, AverageSampleRateProcessed;
    }

    internal static unsafe class MF
    {
        public const uint Version = 0x00020070;
        public const int SampleAllocatorEmpty = unchecked((int)0xC00D4A3E);
        public const uint AnyStream = 0xFFFFFFFE, AllStreams = 0xFFFFFFFE;
        public const uint ReaderEndOfStream = 0x2, ReaderStreamTick = 0x100, ReaderError = 0x1;

        static Guid Media(uint fourcc) { return new Guid(fourcc, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71); }

        public static Guid MajorType = new Guid("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
        public static Guid Subtype = new Guid("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        public static Guid FrameSize = new Guid("1652C33D-D6B2-4012-B834-72030849A37D");
        public static Guid FrameRate = new Guid("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
        public static Guid PixelAspect = new Guid("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
        public static Guid InterlaceMode = new Guid("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
        public static Guid AvgBitrate = new Guid("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
        public static Guid Mpeg2Profile = new Guid("AD76A80B-2D5C-4E0B-B375-64E520137036");
        public static Guid AllSamplesIndependent = new Guid("C9173739-5E56-461C-B713-46FB995CB95F");
        public static Guid YuvMatrix = new Guid("3E23D450-2C75-4D25-A00E-B91670D12327");
        public static Guid VideoPrimaries = new Guid("DBFBE4D7-0740-4EE0-8192-850AB0E21935");
        public static Guid TransferFunction = new Guid("5FB0FCE9-BE5C-4935-A811-EC838F8EED93");
        public static Guid NominalRange = new Guid("C21B8EE5-B956-4071-8DAF-325EDF5CAB11");
        public static Guid AudioChannels = new Guid("37E48BF5-645E-4C5B-89DE-ADA9E29B696A");
        public static Guid AudioRate = new Guid("5FAEEAE7-0290-4C31-9E8A-C534F68D9DBA");
        public static Guid AudioBlockAlign = new Guid("322DE230-9EEB-43BD-AB7A-FF412251541D");
        public static Guid AudioBytesPerSecond = new Guid("1AAB75C8-CFEF-451C-AB95-AC034B8E1731");
        public static Guid AudioBits = new Guid("F2DEB57F-40FA-4764-AA33-ED4F2D1FF669");
        public static Guid AacPayloadType = new Guid("BFBABE79-7434-4D1C-94F0-72A3B9E17188");
        public static Guid AacProfileLevel = new Guid("7632F0E6-9538-4D61-ACDA-EA29C8C14456");

        public static Guid TypeVideo = Media(0x73646976), TypeAudio = Media(0x73647561);
        public static Guid H264 = Media(0x34363248), Hevc = Media(0x43564548), Nv12 = Media(0x3231564E), Rgb32 = Media(22);
        public static Guid Aac = Media(0x1610), Pcm = Media(1);

        public static Guid HardwareTransforms = new Guid("A634A91C-822B-41B9-A494-4DE4643612B0");
        public static Guid DisableThrottling = new Guid("08B845D8-2B74-4AFE-9D53-BE16D2D5AE4F");
        public static Guid D3DManager = new Guid("EC822DA2-E1E9-4B29-A0D8-563C719F5269");
        public static Guid ContainerType = new Guid("150FF23F-4ABC-478B-AC4F-E1916FBA1CCA");
        public static Guid ContainerMp4 = new Guid("DC6CD05D-B9D0-40EF-BD35-FA622C1AB28A");
        public static Guid ContainerFragmentedMp4 = new Guid("9BA876F1-419F-4B77-A1E0-35959D9D4004");
        public static Guid AllocatorBindFlags = new Guid("EACF97AD-065C-4408-BEE3-FDCBFD128BE2");
        public static Guid AllocatorUsage = new Guid("E85FE442-2CA3-486E-A9C7-109DDA609880");
        public static Guid FriendlyName = new Guid("314FFBAE-5B41-4C95-9C19-4E7D586FACE3");
        public static Guid HardwareUrl = new Guid("2FB866AC-B078-4942-AB6C-003D05CDA674");
        public static Guid CategoryVideoEncoder = new Guid("F79EAC7D-E545-4387-BDEE-D647D7BDE42A");

        // encoder settings (ICodecAPI names; the sink writer hands them to the encoder)
        public static Guid EncRateControl = new Guid("1C0608E9-370C-4710-8A58-CB6181C42423");
        public static Guid EncMeanBitrate = new Guid("F7222374-2144-4815-B550-A37F8E12EE52");
        public static Guid EncMaxBitrate = new Guid("9651EAE4-39B9-4EBF-85EF-D7F444EC7465");
        public static Guid EncGopSize = new Guid("95F31B26-95A4-41AA-9303-246A7FC6EEF1");
        public static Guid EncBFrames = new Guid("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
        public static Guid EncQualityVsSpeed = new Guid("98332DF8-03CD-476B-89FA-3F9E442DEC9F");

        public static readonly Guid IidSinkWriterEx = new Guid("588D72AB-5BC1-496A-8714-B70617141B25");
        public static readonly Guid IidDxgiBuffer = new Guid("E7174CFA-1C9E-48B1-8866-626226BFC258");
        public static readonly Guid Iid2DBuffer = new Guid("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB");
        public static Guid IidSampleAllocatorEx = new Guid("545B3A48-3283-4F62-866F-A62D8F598F9F");

        [DllImport("mfplat.dll")] public static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll")] public static extern int MFShutdown();
        [DllImport("mfplat.dll")] public static extern int MFCreateAttributes(out IntPtr attributes, uint initialSize);
        [DllImport("mfplat.dll")] public static extern int MFCreateMediaType(out IntPtr type);
        [DllImport("mfplat.dll")] public static extern int MFCreateSample(out IntPtr sample);
        [DllImport("mfplat.dll")] public static extern int MFCreateMemoryBuffer(uint size, out IntPtr buffer);
        [DllImport("mfplat.dll")] public static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr manager);
        [DllImport("mfplat.dll")] public static extern int MFCreateVideoSampleAllocatorEx(ref Guid iid, out IntPtr allocator);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] public static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IntPtr attributes, out IntPtr writer);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] public static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);

        // IMFAttributes (also the first 30 methods of IMFMediaType and IMFSample)
        public static void Set(IntPtr a, Guid key, uint v) { Com.Check(Vt<Com.FnGU>.At(a, 21)(a, ref key, v), "SetUINT32"); }
        public static void Set(IntPtr a, Guid key, Guid v) { Com.Check(Vt<Com.FnGG>.At(a, 24)(a, ref key, ref v), "SetGUID"); }
        public static void SetPair(IntPtr a, Guid key, uint hi, uint lo) { Com.Check(Vt<Com.FnGQ>.At(a, 22)(a, ref key, ((ulong)hi << 32) | lo), "SetUINT64"); }
        public static void SetUnknown(IntPtr a, Guid key, IntPtr v) { Com.Check(Vt<Com.FnGP>.At(a, 27)(a, ref key, v), "SetUnknown"); }
        public static bool Get(IntPtr a, Guid key, out uint v) { return Vt<Com.FnGOutU>.At(a, 7)(a, ref key, out v) >= 0; }
        public static bool GetPair(IntPtr a, Guid key, out uint hi, out uint lo)
        {
            ulong v;
            bool ok = Vt<Com.FnGOutQ>.At(a, 8)(a, ref key, out v) >= 0;
            hi = ok ? (uint)(v >> 32) : 0; lo = ok ? (uint)v : 0;
            return ok;
        }
        public static bool Get(IntPtr a, Guid key, out Guid v) { return Vt<Com.FnGOutG>.At(a, 10)(a, ref key, out v) >= 0; }
        public static string GetString(IntPtr a, Guid key)
        {
            IntPtr s; uint n;
            if (Vt<Com.FnGOutPOutU>.At(a, 13)(a, ref key, out s, out n) < 0 || s == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(s, (int)n); }
            finally { Marshal.FreeCoTaskMem(s); }
        }
        public static bool Has(IntPtr a, Guid key)
        {
            IntPtr s; uint n;
            if (Vt<Com.FnGOutPOutU>.At(a, 13)(a, ref key, out s, out n) < 0) return false;
            if (s != IntPtr.Zero) Marshal.FreeCoTaskMem(s);
            return true;
        }

        // IMFMediaType
        public static Guid MajorOf(IntPtr type) { Guid g; Vt<Com.FnOutG>.At(type, 33)(type, out g); return g; }

        // IMFSample
        public static void SetTime(IntPtr s, long hns) { Vt<Com.FnL>.At(s, 36)(s, hns); }
        public static void SetDuration(IntPtr s, long hns) { Vt<Com.FnL>.At(s, 38)(s, hns); }
        public static long TimeOf(IntPtr s) { long t; return Vt<Com.FnOutL>.At(s, 35)(s, out t) >= 0 ? t : -1; }
        public static long DurationOf(IntPtr s) { long t; return Vt<Com.FnOutL>.At(s, 37)(s, out t) >= 0 ? t : 0; }
        public static int BufferAt(IntPtr s, uint index, out IntPtr buffer) { return Vt<Com.FnUOutP>.At(s, 40)(s, index, out buffer); }
        public static int AddBuffer(IntPtr s, IntPtr buffer) { return Vt<Com.FnP>.At(s, 42)(s, buffer); }

        // IMFMediaBuffer
        public static int Lock(IntPtr b, out IntPtr data, out uint max) { uint cur; return Vt<Com.FnLock>.At(b, 3)(b, out data, out max, out cur); }
        public static void Unlock(IntPtr b) { Vt<Com.Fn>.At(b, 4)(b); }
        public static void SetLength(IntPtr b, uint n) { Vt<Com.FnU>.At(b, 6)(b, n); }
        // IMF2DBuffer
        public static bool ContiguousLength(IntPtr b2d, out uint n) { return Vt<Com.FnOutU>.At(b2d, 7)(b2d, out n) >= 0; }
        // IMFDXGIBuffer
        public static int Resource(IntPtr dxgiBuffer, Guid iid, out IntPtr res) { return Vt<Com.FnGOutP>.At(dxgiBuffer, 3)(dxgiBuffer, ref iid, out res); }
        public static uint Subresource(IntPtr dxgiBuffer) { uint i; return Vt<Com.FnOutU>.At(dxgiBuffer, 4)(dxgiBuffer, out i) >= 0 ? i : 0; }

        // IMFDXGIDeviceManager
        public static int ResetDevice(IntPtr mgr, IntPtr device, uint token) { return Vt<Com.FnPU>.At(mgr, 7)(mgr, device, token); }

        // IMFVideoSampleAllocatorEx
        public static int AllocatorSetManager(IntPtr al, IntPtr mgr) { return Vt<Com.FnP>.At(al, 3)(al, mgr); }
        public static void AllocatorUninit(IntPtr al) { Vt<Com.Fn>.At(al, 4)(al); }
        public static int AllocatorGet(IntPtr al, out IntPtr sample) { return Vt<Com.FnOutP>.At(al, 6)(al, out sample); }
        public static int AllocatorInit(IntPtr al, uint initial, uint max, IntPtr attrs, IntPtr type) { return Vt<Com.FnUUPP>.At(al, 7)(al, initial, max, attrs, type); }

        // IMFSinkWriter
        public static int AddStream(IntPtr w, IntPtr type, out uint index) { return Vt<Com.FnPOutU>.At(w, 3)(w, type, out index); }
        public static int SetInputType(IntPtr w, uint index, IntPtr type, IntPtr encoding) { return Vt<Com.FnUPP>.At(w, 4)(w, index, type, encoding); }
        public static int BeginWriting(IntPtr w) { return Vt<Com.Fn>.At(w, 5)(w); }
        public static int WriteSample(IntPtr w, uint index, IntPtr sample) { return Vt<Com.FnUP>.At(w, 6)(w, index, sample); }
        public static int Finalize(IntPtr w) { return Vt<Com.Fn>.At(w, 11)(w); }
        public static bool Statistics(IntPtr w, uint index, out MF_SINK_WRITER_STATISTICS st)
        {
            st = new MF_SINK_WRITER_STATISTICS();
            st.cb = (uint)sizeof(MF_SINK_WRITER_STATISTICS);
            fixed (MF_SINK_WRITER_STATISTICS* p = &st) return Vt<Com.FnUP>.At(w, 13)(w, index, (IntPtr)p) >= 0;
        }
        // IMFSinkWriterEx
        public static int TransformFor(IntPtr wex, uint stream, uint n, out Guid category, out IntPtr transform)
        {
            return Vt<Com.FnUUOutGOutP>.At(wex, 14)(wex, stream, n, out category, out transform);
        }
        // IMFTransform
        public static int TransformAttributes(IntPtr t, out IntPtr attrs) { return Vt<Com.FnOutP>.At(t, 8)(t, out attrs); }

        // IMFSourceReader
        public static int NativeType(IntPtr r, uint stream, out IntPtr type) { return Vt<Com.FnUUOutP>.At(r, 5)(r, stream, 0, out type); }
        public static int SelectStream(IntPtr r, uint stream, bool on) { return Vt<Com.FnUI>.At(r, 4)(r, stream, on ? 1 : 0); }
        public static int ReadSample(IntPtr r, uint stream, out uint actual, out uint flags, out long time, out IntPtr sample)
        {
            return Vt<Com.FnRead>.At(r, 9)(r, stream, 0, out actual, out flags, out time, out sample);
        }
    }

    #endregion

    #region Capture interop (Windows.Graphics.Capture)

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IGraphicsCaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);
        [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    /// <summary>Gets the DXGI object (a texture) out of a Windows Runtime Direct3D surface.</summary>
    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out IntPtr p);
    }

    #endregion

    #region WASAPI

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    internal static class Wasapi
    {
        public const int Render = 0, Capture = 1, RoleConsole = 0, ClsctxAll = 23;
        public const uint Loopback = 0x00020000, NoPersist = 0x00080000;
        public const uint BufferSilent = 0x2, BufferDiscontinuity = 0x1, BufferTimestampError = 0x4;
        public const int DeviceInvalidated = unchecked((int)0x88890004), NotFound = unchecked((int)0x80070490);
        public static readonly Guid IidAudioClient = typeof(IAudioClient).GUID;
        public static readonly Guid IidCaptureClient = typeof(IAudioCaptureClient).GUID;
        public static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00AA00389B71");
        public static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00AA00389B71");
    }

    #endregion

    internal static class RecNative
    {
        [DllImport("kernel32.dll")] public static extern bool QueryPerformanceCounter(out long value);
        [DllImport("kernel32.dll")] public static extern bool QueryPerformanceFrequency(out long value);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
        public const uint EsContinuous = 0x80000000, EsSystemRequired = 1, EsDisplayRequired = 2;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool GetDiskFreeSpaceEx(string dir, out ulong freeForCaller, out ulong total, out ulong free);
        [DllImport("avrt.dll", CharSet = CharSet.Unicode)] public static extern IntPtr AvSetMmThreadCharacteristics(string task, ref uint index);
        [DllImport("avrt.dll")] public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref RECT rect, IntPtr data);

        static readonly long frequency = Frequency();
        static long Frequency() { long f; QueryPerformanceFrequency(out f); return f > 0 ? f : 10000000; }

        /// <summary>The performance counter in 100 ns units: the clock every video frame and sound packet is stamped with.</summary>
        public static long Now()
        {
            long c;
            QueryPerformanceCounter(out c);
            // split so the multiplication can't overflow on machines that have been up for weeks
            return c / frequency * 10000000 + c % frequency * 10000000 / frequency;
        }
    }
}
